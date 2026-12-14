/*
 * MotionService.cpp - see MotionService.h.
 */

#include <Motion/MotionService.h>

#include <Interface/LinkService.h>

#include <Motion/MoveDebugFlags.h>
#include <Motion/MoveTiming.h>
#include <Motion/StepTimer.h>
#include <Platform/Activity.h>
#include <Platform/LocalClock.h>
#include <Platform/ProcessHelpers.h>

#include <poll.h>

#include <cinttypes>

#include <cstring>

namespace Duet::Sbc
{

	namespace
	{
		// Room for a good many moves in flight. A submission that does not fit is reported to the
		// caller rather than dropped, so this only has to absorb the gap between DCS handing moves
		// over in bursts and the motion thread taking them up.
		constexpr size_t kSubmissionCapacity = 256 * 1024;

		// Forced positions are rare - homing, probing, G92, a reconfiguration - and the motion thread
		// takes every one of them within a millisecond. Room for a burst, not for a backlog.
		constexpr size_t kForcedPositionCapacity = 8 * 1024;
		// A feedhold request carries nothing; the ring only has to hold the fact that one was asked
		// for. Several arriving at once collapse into one stop, which is what they mean anyway
		constexpr size_t kFeedholdCapacity = 1024;
	}

	MotionService::MotionService(LinkService& link)
		: m_link(&link)
		, m_sink(link)
		, m_submissions(kSubmissionCapacity)
		, m_forcedPositions(kForcedPositionCapacity)
		, m_feedholdRequests(kFeedholdCapacity)
	{
		// The controller stops an endstop move itself. Where the drives should end up is decided in
		// DuetControlServer, from the positions this side can evaluate - see GetPositionAt - so all
		// that happens here is handing the report on
		link.SetMotionStoppedCallback(
			[this](uint32_t whenTriggered, uint32_t moveId,
				   std::span<const duet::spi::protocol::MotionStoppedDriver> drivers)
			{
				PostMotionStopped(whenTriggered, moveId, drivers);
			});
	}

	MotionService::~MotionService()
	{
		Stop();
	}

	bool MotionService::Init()
	{
		if (m_initialised.load(std::memory_order_acquire))
		{
			return true;
		}
		if (!m_move.Init())
		{
			return false;
		}
		m_move.GetScheduleMoveBuilder().SetSink(&m_sink);

		const Motion::MachineConfig& config = m_move.GetConfig();
		for (unsigned int i = 0; i < numRings; ++i)
		{
			m_rings[i].Init(m_move, config.numDdasPerRing);
			m_rings[i].SetGracePeriod(MillisToStepClocks(config.gracePeriodMs));

			// The callback context carries the ring index as well as `this`. The DDA does not know
			// which ring it belongs to, and the events it produces have to name one.
			m_retirementContext[i] = RetirementContext{this, i};
			m_rings[i].SetRetirementCallback(&MotionService::OnMoveRetired, &m_retirementContext[i]);
		}
		// Released after the rings are built, so a caller that sees it set sees closed rings
		m_initialised.store(true, std::memory_order_release);
		return true;
	}

	void MotionService::Configure(const Motion::MachineConfig& config)
	{
		m_move.Configure(config);
		WakeForWork();
	}

	void MotionService::Start(int rtPriority)
	{
		if (m_thread.joinable())
		{
			return;
		}
		m_stop.store(false, std::memory_order_release);
		m_thread = std::thread([this, rtPriority] {
			NameCurrentThread("DuetRT motion");
			if (rtPriority > 0)
			{
				// Below the interface thread's, deliberately: a late transfer loses the link, while
				// a late move preparation only costs a hiccup that every board slips by together.
				(void)SetCurrentThreadRealtimePriority(rtPriority);
			}
			// The link this engine reports to, whatever other handles the process has
			const ThreadLogSink logTo(m_link->DebugLog());
			Run();
		});
	}

	void MotionService::Stop()
	{
		m_stop.store(true, std::memory_order_release);
		m_wake.Signal();
		if (m_thread.joinable())
		{
			m_thread.join();
		}
	}

	void MotionService::WakeForWork() noexcept
	{
		if (LocalClock::IsPinned())
		{
			m_wake.Signal();
		}
	}

	void MotionService::Run()
	{
		const Activity::Running running;
		while (!m_stop.load(std::memory_order_acquire))
		{
			SpinOnce();
			// A fixed tick rather than the interval the rings ask for. Spin returns how long it may
			// be before more preparation is needed, but a move submitted a moment later needs
			// picking up sooner than that, and there is no cost to asking again. A pinned clock stands
			// still between moves, so then only the clock moving or work being handed over
			// (WakeForWork) is a reason to spin again.
			pollfd wake{m_wake.Fd(), POLLIN, 0};
			{
				const Activity::WaitingOn waiting({&wake, 1});
				(void)::poll(&wake, 1, LocalClock::IsPinned() ? -1 : 1);
			}
			m_wake.Drain();
		}
	}

	void MotionService::SpinOnce()
	{
		// Before the submissions, so that a move queued after a position was forced is planned from
		// that position rather than from the one it replaced
		DrainFeedholds();
		DrainForcedPositions();
		DrainSubmissions();

		for (unsigned int i = 0; i < numRings; ++i)
		{
			if (m_ringState[i].waitingForEmpty.load(std::memory_order_relaxed))
			{
				(void)m_rings[i].SetWaitingToEmpty();
			}

			// Both arguments as upstream's Move::Spin computes them. shouldStartMove in particular
			// is local timing - hold off briefly so lookahead has moves to work with, but not for
			// ever - and not something DuetControlServer can answer. It may still force the issue,
			// which is what the flag it sets is for.
			const bool shouldStartMove =
				m_rings[i].ShouldStartMove() || m_ringState[i].shouldStartMove.load(std::memory_order_relaxed);
			const bool signalMoveCompletion = !m_rings[i].CanAddMove();

			(void)m_rings[i].Spin(
				MoveTiming::usualMinimumPreparedTime, SimulationMode::Off, signalMoveCompletion, shouldStartMove);
		}

		m_move.AdvanceTrackers(StepTimer::GetMovementTimerTicks());
		PublishPositions();
	}

	bool MotionService::IsWellFormedSubmission(std::span<const uint8_t> record) noexcept
	{
		if (record.data() == nullptr || record.size() < sizeof(Motion::MoveParamsHeader))
		{
			return false;
		}

		// numDrives says where the direction vector starts and how far both trailing arrays run, so
		// it decides what InitFromParams reads. A record that does not carry the drives it claims
		// would have it read past the end - checking the header alone is not enough.
		const auto& params = *reinterpret_cast<const Motion::MoveParamsHeader *>(record.data());
		return params.numDrives <= maxAxesPlusExtruders
			&& record.size() >= Motion::MoveParamsLength(params.numDrives);
	}

	void MotionService::DrainSubmissions()
	{
		while (const std::optional<ByteSpan> record = m_submissions.Peek())
		{
			if (!IsWellFormedSubmission(*record))
			{
				m_submissions.Consume();
				continue;
			}

			const auto& params = *reinterpret_cast<const Motion::MoveParamsHeader *>(record->data());
			const unsigned int ring = RingOf(params);

			// Stop taking moves once the ring is full, and leave the rest where they are: the ring
			// is a queue, so a move taken out of order would be planned against the wrong neighbour.
			if (!m_rings[ring].CanAddMove())
			{
				break;
			}

			const MovementError err = m_rings[ring].AddMove(params);
			if (err != MovementError::Ok && err != MovementError::NoMovement)
			{
				PostMoveFailed(ring, params.moveId, err);
			}
			else if (err == MovementError::NoMovement)
			{
				// Nothing to do, but DCS is still waiting to hear that this move is done with.
				PostMoveCompleted(ring, params.moveId);
			}
			ConsumeSubmission(params);
		}
	}

	void MotionService::DiscardSubmissionsFor(unsigned int ring)
	{
		while (const std::optional<ByteSpan> record = m_submissions.Peek())
		{
			if (!IsWellFormedSubmission(*record))
			{
				m_submissions.Consume();
				continue;
			}

			const auto& params = *reinterpret_cast<const Motion::MoveParamsHeader *>(record->data());
			if (RingOf(params) != ring)
			{
				break;
			}
			ConsumeSubmission(params);
		}
	}

	unsigned int MotionService::RingOf(const Motion::MoveParamsHeader& params) noexcept
	{
		return (params.ringNumber < numRings) ? params.ringNumber : 0;
	}

	uint32_t MotionService::MinimumClocksFor(const Motion::MoveParamsHeader& params) noexcept
	{
		constexpr auto limit = static_cast<float>(DDARing::maxUncommittedClocks);
		return (params.totalDistance < params.requestedSpeed * limit)
			? static_cast<uint32_t>(params.totalDistance / params.requestedSpeed)
			: static_cast<uint32_t>(limit);
	}

	void MotionService::ConsumeSubmission(const Motion::MoveParamsHeader& params)
	{
		// The record is not to be read once it has been consumed
		RingState& ringState = m_ringState[RingOf(params)];
		const uint32_t clocks = MinimumClocksFor(params);
		m_submissions.Consume();
		ringState.pendingClocks.fetch_sub(clocks, std::memory_order_relaxed);
		ringState.pendingMoves.fetch_sub(1, std::memory_order_release);
	}

	void MotionService::PublishPositions()
	{
		// Filled in place, so the arrays are not built elsewhere and then copied
		m_snapshot.Update(
			[this](PositionSnapshot& snapshot) noexcept
			{
				const uint32_t now = StepTimer::GetMovementTimerTicks();
				snapshot.whenTicks = now;
				// The spans are deduced from the arrays, so the lengths cannot drift from the things
				// they describe
				m_move.GetMotorPositions(snapshot.positions);
				m_move.GetLivePositions(snapshot.livePositions, now);
			});
	}

	size_t MotionService::GetMotorPositions(std::span<int32_t> positions, uint32_t *whenTicks) const
	{
		return ReadSnapshot(positions, whenTicks, &PositionSnapshot::positions);
	}

	size_t MotionService::GetLivePositions(std::span<int32_t> positions, uint32_t *whenTicks) const
	{
		return ReadSnapshot(positions, whenTicks, &PositionSnapshot::livePositions);
	}

	size_t MotionService::ReadSnapshot(std::span<int32_t> positions, uint32_t *whenTicks,
									   int32_t (PositionSnapshot::*source)[maxAxesPlusExtruders]) const
	{
		if (positions.empty())
		{
			return 0;
		}
		const size_t toCopy = std::min(positions.size(), maxAxesPlusExtruders);

		const uint32_t when = m_snapshot.Read(
			[&](const PositionSnapshot& snapshot) noexcept
			{
				std::memcpy(positions.data(), snapshot.*source, toCopy * sizeof(int32_t));
				return snapshot.whenTicks;
			});
		if (whenTicks != nullptr)
		{
			*whenTicks = when;
		}
		return toCopy;
	}

	bool MotionService::SetMotorPositions(uint32_t driveMask, std::span<const int32_t> positions)
	{
		// A drive the caller did not supply a position for cannot be set, whatever the mask says.
		// maxAxesPlusExtruders is also the width of the mask, so a full array names every drive
		const size_t count = std::min(positions.size(), maxAxesPlusExtruders);
		static_assert(maxAxesPlusExtruders <= 32, "a drive mask is 32 bits wide");
		const uint32_t suppliedDrives =
			(count >= maxAxesPlusExtruders) ? 0xFFFFFFFFu : ((1u << count) - 1u);

		ForcedPositions forced;
		forced.driveMask = driveMask & suppliedDrives;
		std::memcpy(forced.positions, positions.data(), count * sizeof(int32_t));
		if (!m_forcedPositions.Write(AsBytes(forced)))
		{
			return false;
		}
		WakeForWork();
		return true;
	}

	void MotionService::DrainForcedPositions()
	{
		while (const std::optional<ByteSpan> record = m_forcedPositions.Peek())
		{
			if (record->size() >= sizeof(ForcedPositions))
			{
				ForcedPositions forced{};
				std::memcpy(&forced, record->data(), sizeof(forced));

				const LogicalDrivesBitmap drives{forced.driveMask};
				m_move.SetMotorPositions(drives, forced.positions);

				// The rings hold the endpoint each drive was last planned to, and DDA::Prepare turns
				// a move into steps by differencing against it. Leaving that behind would make the
				// next move travel the gap between where the machine was told it is and where the
				// last move meant to leave it - the whole of the homing move, after homing.
				for (auto& ring : m_rings)
				{
					ring.SetLastEndpoints(drives, forced.positions);
				}
				m_forcedPositionsApplied.fetch_add(1, std::memory_order_relaxed);
			}
			m_forcedPositions.Consume();
		}
	}

	bool MotionService::RequestStop(DDARing::StopKind kind)
	{
		const uint8_t token = static_cast<uint8_t>(kind);
		if (!m_feedholdRequests.Write({&token, 1}))
		{
			return false;
		}
		WakeForWork();
		return true;
	}

	void MotionService::DrainFeedholds()
	{
		bool asked = false;
		DDARing::StopKind kind = DDARing::StopKind::AtExistingJunction;
		while (const std::optional<ByteSpan> record = m_feedholdRequests.Peek())
		{
			if (!record->empty())
			{
				// Several requests collapse into one stop, and the strongest wins: a feedhold asked
				// for while an ordinary pause was still queued must not be weakened into a search
				const auto requested = static_cast<DDARing::StopKind>((*record)[0]);
				if (!asked || requested == DDARing::StopKind::PlannedDeceleration)
				{
					kind = requested;
				}
			}
			asked = true;
			m_feedholdRequests.Consume();
		}
		if (!asked)
		{
			return;
		}

		// Only the first ring stops. A second motion system would need its own stopping point and its
		// own restore data, and M596 is what brings one into existence
		// TODO extend this to every ring when multiple motion systems land
		DDARing::FeedholdOutcome outcome{};
		if (kind == DDARing::StopKind::PlannedDeceleration)
		{
			m_rings[0].Feedhold(outcome);
		}
		else
		{
			m_rings[0].PauseMoves(outcome);
		}

		if (outcome.stopped)
		{
			// The moves already handed over are the rest of the path the purge has just cancelled.
			// A stop that found nothing to purge keeps them: the ring is draining as it was and
			// every move still in hand is one the machine is going to make
			DiscardSubmissionsFor(0);
		}

		// Seqlock, as for the position snapshot: the reader is a managed thread that may stop for a
		// garbage collection part-way through the read
		const uint32_t sequence = m_feedholdSequence.load(std::memory_order_relaxed);
		m_feedholdSequence.store(sequence + 1, std::memory_order_release);
		std::atomic_thread_fence(std::memory_order_release);

		m_feedholdResult.sequence = sequence / 2 + 1;
		m_feedholdResult.firstPurgedMoveId = outcome.firstPurgedMoveId;
		m_feedholdResult.movesPurged = outcome.movesPurged;
		m_feedholdResult.lastSurvivingMoveId = outcome.lastSurvivingMoveId;
		m_feedholdResult.stopped = outcome.stopped;
		for (size_t drive = 0; drive < maxAxesPlusExtruders; ++drive)
		{
			// Read after the purge, so the last move in the ring is the one the machine stops on
			m_feedholdResult.restEndpoints[drive] = m_rings[0].GetLastEndpoint(drive);
		}

		std::atomic_thread_fence(std::memory_order_release);
		m_feedholdSequence.store(sequence + 2, std::memory_order_release);
	}

	MotionService::FeedholdResult MotionService::GetFeedholdResult() const
	{
		for (;;)
		{
			const uint32_t before = m_feedholdSequence.load(std::memory_order_acquire);
			if ((before & 1u) != 0)
			{
				continue; // a write is in progress
			}
			std::atomic_thread_fence(std::memory_order_acquire);

			const FeedholdResult result = m_feedholdResult;

			std::atomic_thread_fence(std::memory_order_acquire);
			if (m_feedholdSequence.load(std::memory_order_acquire) == before)
			{
				return result;
			}
		}
	}

	std::optional<Motion::DriveLocation> MotionService::GetPositionAt(uint32_t moveId, size_t drive,
																	   uint32_t whenTicks) const
	{
		// A trigger time is on the controller's raw step clock and the move is timed in the movement
		// timebase. Both are the controller's clock, so this side's fit of it plays no part
		return m_move.GetCheckedMoves().Locate(moveId, drive, StepTimer::ConvertLocalToMovementTime(whenTicks));
	}

	bool MotionService::CanAddMove(unsigned int ring) const
	{
		// DuetControlServer starts the engine on a thread of its own while the G-code channels are
		// already running, so a move can be offered before the rings exist. No room is the answer
		// it already retries on
		return ring < numRings && m_initialised.load(std::memory_order_acquire)
			&& m_rings[ring].CanAddMove(m_ringState[ring].pendingMoves.load(std::memory_order_acquire),
										m_ringState[ring].pendingClocks.load(std::memory_order_relaxed));
	}

	bool MotionService::SubmitMove(std::span<const uint8_t> params)
	{
		// Reject a malformed record here rather than dropping it on the motion thread, so the caller
		// finds out that the move it is waiting on will never happen.
		if (!IsWellFormedSubmission(params))
		{
			return false;
		}

		// Counted before the motion thread can take it up
		const auto& header = *reinterpret_cast<const Motion::MoveParamsHeader *>(params.data());
		RingState& ringState = m_ringState[RingOf(header)];
		const uint32_t clocks = MinimumClocksFor(header);
		ringState.pendingClocks.fetch_add(clocks, std::memory_order_relaxed);
		ringState.pendingMoves.fetch_add(1, std::memory_order_relaxed);

		if (!m_submissions.Write(params))
		{
			ringState.pendingClocks.fetch_sub(clocks, std::memory_order_relaxed);
			ringState.pendingMoves.fetch_sub(1, std::memory_order_relaxed);
			m_submissionsDropped.fetch_add(1, std::memory_order_relaxed);
			return false;
		}
		WakeForWork();
		return true;
	}

	void MotionService::SetRingState(unsigned int ring, bool shouldStartMove, bool waitingForEmpty)
	{
		if (ring < numRings)
		{
			m_ringState[ring].shouldStartMove.store(shouldStartMove, std::memory_order_relaxed);
			m_ringState[ring].waitingForEmpty.store(waitingForEmpty, std::memory_order_relaxed);
			WakeForWork();
		}
	}

	uint32_t MotionService::GetScheduledMoves(unsigned int ring) const
	{
		return (ring < numRings) ? m_rings[ring].GetScheduledMoves() : 0;
	}

	uint32_t MotionService::GetCompletedMoves(unsigned int ring) const
	{
		return (ring < numRings) ? m_rings[ring].GetCompletedMoves() : 0;
	}

	MotionService::Stats MotionService::GetStats() const
	{
		Stats stats{};
		stats.segmentsCreated = MoveSegment::NumCreated();
		stats.movementDelayTicks = StepTimer::GetMovementDelay();
		stats.submissionsDropped = m_submissionsDropped.load(std::memory_order_relaxed);
		stats.forcedPositionsApplied = m_forcedPositionsApplied.load(std::memory_order_relaxed);
		stats.droppedSchedulePackets = m_move.GetScheduleMoveBuilder().GetDroppedPackets();
		for (unsigned int i = 0; i < numRings; ++i)
		{
			stats.rings[i] = m_rings[i].GetStats();
		}
		return stats;
	}

	void MotionService::ResetStats()
	{
		for (auto& ring : m_rings)
		{
			ring.ResetStats();
		}
	}

	void MotionService::OnMoveRetired(const DDA& dda, void *context) noexcept
	{
		const auto& ctx = *static_cast<const RetirementContext *>(context);
		MotionService& self = *ctx.service;
		if (self.m_move.GetDebugFlags(Module::Move).IsBitSet(MoveDebugFlags::printAllMoves))
		{
			LogRetiredMove(self.m_move, ctx.ring, dda);
		}
		self.PostMoveCompleted(ctx.ring, dda.GetMoveId());

		// Nothing is reported for an endstop move. Its planned endpoints are not where the machine
		// ended up - that is the whole point of it stopping short - and DCS has already been told the
		// stop and worked out the real position from the trigger timestamp. Sending the planned
		// endpoints afterwards would overwrite the corrected ones with the ones that were never
		// reached, which is the failure this arrangement exists to remove
	}

	void MotionService::LogRetiredMove(const Motion::MotionSystem& move, unsigned int ring, const DDA& dda) noexcept
	{
		if (dda.IsCheckingEndstops())
		{
			// Its end point is where it would have gone; where it stopped is in DCS's endstop lines
			DebugPrintf("Move %" PRIu32 " retired on ring %u; it checked endstops\n", dda.GetMoveId(), ring);
			return;
		}
		DebugPrintf("Move %" PRIu32 " retired on ring %u at motor positions [", dda.GetMoveId(), ring);
		const int32_t* const endPoint = dda.DriveCoordinates();
		for (size_t axis = 0; axis < move.GetTotalAxes(); ++axis)
		{
			DebugPrintf((axis == 0) ? "%" PRId32 : " %" PRId32, endPoint[axis]);
		}
		DebugPrintf("]\n");
	}

	void MotionService::PostMotionStopped(uint32_t whenTriggered, uint32_t moveId,
										  std::span<const duet::spi::protocol::MotionStoppedDriver> drivers)
	{
		if (drivers.empty() || m_link == nullptr)
		{
			return;
		}

		const size_t numDrivers = std::min(drivers.size(), duet::spi::protocol::MaxMotionStoppedDrivers);

		MotionStoppedEvent event{};
		event.header.type = static_cast<uint16_t>(InboundEventType::MotionStopped);
		event.whenTriggered = whenTriggered;
		event.moveId = moveId;
		event.numDrivers = static_cast<uint8_t>(numDrivers);

		MotionStoppedDriverEntry entries[duet::spi::protocol::MaxMotionStoppedDrivers]{};
		for (size_t i = 0; i < numDrivers; ++i)
		{
			entries[i].boardAddress = drivers[i].boardAddress;
			entries[i].driverNumber = drivers[i].driverNumber;
		}

		m_link->PostEventFromOtherThread(InboundEventType::MotionStopped, AsBytes(event),
										 AsBytes(entries, numDrivers * sizeof(MotionStoppedDriverEntry)));
	}

	void MotionService::PostMoveCompleted(unsigned int ring, uint32_t moveId)
	{
		MoveCompletedEvent event{};
		event.header.type = static_cast<uint16_t>(InboundEventType::MoveCompleted);
		event.moveId = moveId;
		// The running total is per ring, and it is what DCS checks for a missed event: quoting
		// another ring's total would make that check fire on every move.
		event.completedMoves = GetCompletedMoves(ring);
		event.ring = static_cast<uint8_t>(ring);
		m_link->PostEventFromOtherThread(InboundEventType::MoveCompleted, AsBytes(event));
	}

	void MotionService::PostMoveFailed(unsigned int ring, uint32_t moveId, MovementError error)
	{
		MoveFailedEvent event{};
		event.header.type = static_cast<uint16_t>(InboundEventType::MoveFailed);
		event.moveId = moveId;
		event.ring = static_cast<uint8_t>(ring);
		event.error = static_cast<uint8_t>(error);
		m_link->PostEventFromOtherThread(InboundEventType::MoveFailed, AsBytes(event));
	}
}
