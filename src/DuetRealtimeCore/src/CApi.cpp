#include "CApi.h"

#include <Config/Configuration.h>
#include <Motion/StepTimer.h>
#include <Motion/MotionService.h>
#include <Interface/LinkService.h>
#include <Interface/SPI/SpiTransfer.h>
#include <Hardware/Emulator/EmulatorLink.h>
#include <Interface/TransportFactory.h>
#include <Platform/Activity.h>
#include <Platform/LocalClock.h>

#include <algorithm>
#include <atomic>
#include <cstring>
#include <exception>
#include <optional>
#include <string>
#include <string_view>

using Duet::Sbc::Config;
using Duet::Sbc::LinkService;

struct DuetRTHandle
{
	Config config;
	LinkService interface;
	Duet::Sbc::MotionService motion;
	explicit DuetRTHandle(const Config& cfg)
		: config(cfg)
		, interface(cfg, Duet::Sbc::CreateTransport(cfg))
		, motion(interface)
	{
	}
};

namespace
{

	void CopyError(char* buf, int32_t len, const std::string& msg)
	{
		if (buf != nullptr && len > 0)
		{
			const size_t n = std::min<size_t>(msg.size(), static_cast<size_t>(len - 1));
			std::memcpy(buf, msg.data(), n);
			buf[n] = '\0';
		}
	}

	Config FromC(const DuetRTConfig* c)
	{
		Config cfg;
		if (c == nullptr)
		{
			return cfg;
		}
		if (c->spiDevice)
			cfg.spiDevice = c->spiDevice;
		if (c->spiFrequency)
			cfg.spiFrequency = c->spiFrequency;
		cfg.spiTransferMode = c->spiTransferMode;
		if (c->bufferSize > 0)
			cfg.bufferSize = static_cast<size_t>(c->bufferSize);
		if (c->gpioChipDevice)
			cfg.gpioChipDevice = c->gpioChipDevice;
		cfg.transferReadyPin = c->transferReadyPin;
		cfg.dataAvailablePin = c->dataAvailablePin;
		cfg.sbcDataAvailablePin = c->sbcDataAvailablePin;
		cfg.isolateInterfaceThread = c->isolateInterfaceThread != 0;
		cfg.isolatedCoreId = c->isolatedCoreId;
		cfg.useRealtimeScheduling = c->useRealtimeScheduling != 0;
		cfg.interfaceRtPriority = c->interfaceRtPriority;
		cfg.sbcConnectTimeout = c->sbcConnectTimeout;
		cfg.sbcTransferTimeout = c->sbcTransferTimeout;
		cfg.sbcConnectionTimeout = c->sbcConnectionTimeout;
		cfg.sbcConnectionKeepAliveInterval = c->sbcConnectionKeepAliveInterval;
		cfg.maxSbcRetries = c->maxSbcRetries;
		cfg.updateOnly = c->updateOnly != 0;
		cfg.transport = static_cast<Duet::Sbc::TransportKind>(c->transport);
		if (c->socketPath)
			cfg.socketPath = c->socketPath;
		cfg.spiHardware = static_cast<Duet::Sbc::SpiHardwareKind>(c->spiHardware);
		if (c->emulatorSocketPath)
			cfg.emulatorSocketPath = c->emulatorSocketPath;
		return cfg;
	}

	// Sends what the calling thread logs during one call to the handle's link. The managed threads that
	// call in have no ThreadLogSink of their own, and a process-wide sink would send one handle's lines
	// to another's link
	class LogToHandle
	{
	  public:
		explicit LogToHandle(DuetRTHandle* h) noexcept
		{
			if (h != nullptr)
			{
				m_logTo.emplace(h->interface.DebugLog());
			}
		}

	  private:
		std::optional<Duet::Sbc::ThreadLogSink> m_logTo;
	};

} // namespace

extern "C"
{

	void DuetRT_DefaultConfig(DuetRTConfig* config)
	{
		if (config == nullptr)
		{
			return;
		}
		const Config def;
		std::memset(config, 0, sizeof(*config));
		// String fields left null -> Create uses defaults. Numeric fields set from defaults.
		config->spiFrequency = def.spiFrequency;
		config->spiTransferMode = def.spiTransferMode;
		config->bufferSize = static_cast<int32_t>(def.bufferSize);
		config->transferReadyPin = def.transferReadyPin;
		config->dataAvailablePin = def.dataAvailablePin;
		config->sbcDataAvailablePin = def.sbcDataAvailablePin;
		config->isolateInterfaceThread = def.isolateInterfaceThread ? 1 : 0;
		config->isolatedCoreId = def.isolatedCoreId;
		config->useRealtimeScheduling = def.useRealtimeScheduling ? 1 : 0;
		config->interfaceRtPriority = def.interfaceRtPriority;
		config->sbcConnectTimeout = def.sbcConnectTimeout;
		config->sbcTransferTimeout = def.sbcTransferTimeout;
		config->sbcConnectionTimeout = def.sbcConnectionTimeout;
		config->sbcConnectionKeepAliveInterval = def.sbcConnectionKeepAliveInterval;
		config->maxSbcRetries = def.maxSbcRetries;
		config->updateOnly = def.updateOnly ? 1 : 0;
		config->transport = static_cast<int32_t>(def.transport);
		config->spiHardware = static_cast<int32_t>(def.spiHardware);
	}

	DuetRTHandle* DuetRT_Create(const DuetRTConfig* config, char* errorBuf, int32_t errorBufLen)
	{
		try
		{
			return new DuetRTHandle(FromC(config));
		}
		catch (const std::exception& e)
		{
			CopyError(errorBuf, errorBufLen, e.what());
			return nullptr;
		}
		catch (...)
		{
			CopyError(errorBuf, errorBufLen, "Unknown error creating SBC interface");
			return nullptr;
		}
	}

	int32_t DuetRT_Connect(DuetRTHandle* h, char* errorBuf, int32_t errorBufLen)
	{
		const LogToHandle logTo(h);
		if (h == nullptr)
			return -1;
		try
		{
			h->interface.Connect();
			return 0;
		}
		catch (const std::exception& e)
		{
			CopyError(errorBuf, errorBufLen, e.what());
			return -1;
		}
		catch (...)
		{
			CopyError(errorBuf, errorBufLen, "Unknown error connecting");
			return -1;
		}
	}

	void DuetRT_Start(DuetRTHandle* h)
	{
		const LogToHandle logTo(h);
		if (h != nullptr)
			h->interface.Start();
	}

	void DuetRT_Stop(DuetRTHandle* h)
	{
		const LogToHandle logTo(h);
		if (h != nullptr)
			h->interface.Stop();
	}

	// --- Outbound ---

	int64_t DuetRT_QueueMessage(DuetRTHandle* h, uint32_t flags, const char* message, int32_t length)
	{
		const LogToHandle logTo(h);
		if (h == nullptr)
			return -1;
		const uint32_t seq = h->interface.QueueMessage(
			flags, (message != nullptr && length > 0)
					   ? std::string_view{message, static_cast<size_t>(length)}
					   : std::string_view{});
		return (seq != 0) ? static_cast<int64_t>(seq) : -1;
	}

	int64_t DuetRT_QueueCanMessage(DuetRTHandle* h,
								   uint16_t txToken,
								   uint16_t msgType,
								   uint16_t replyType,
								   uint8_t dstAddress,
								   int32_t isResponse,
								   const uint8_t* payload,
								   int32_t length)
	{
		const LogToHandle logTo(h);
		if (h == nullptr)
			return -1;
		const uint32_t seq =
			h->interface.QueueCanMessage(txToken,
										 msgType,
										 replyType,
										 dstAddress,
										 isResponse != 0,
										 (payload != nullptr && length > 0)
											 ? Duet::Sbc::ByteSpan{payload, static_cast<size_t>(length)}
											 : Duet::Sbc::ByteSpan{});
		return (seq != 0) ? static_cast<int64_t>(seq) : -1;
	}

	int64_t DuetRT_QueueEnableCan(DuetRTHandle* h, int32_t enable, uint32_t requestId)
	{
		const LogToHandle logTo(h);
		if (h == nullptr)
			return -1;
		const uint32_t seq = h->interface.QueueEnableCan(enable != 0, requestId);
		return (seq != 0) ? static_cast<int64_t>(seq) : -1;
	}

	void DuetRT_RequestEmergencyStop(DuetRTHandle* h, uint32_t requestId)
	{
		const LogToHandle logTo(h);
		if (h != nullptr)
			h->interface.RequestEmergencyStop(requestId);
	}

	void DuetRT_RequestReset(DuetRTHandle* h, uint32_t requestId)
	{
		const LogToHandle logTo(h);
		if (h != nullptr)
			h->interface.RequestReset(requestId);
	}

	int32_t DuetRT_RequestFirmwareUpdate(DuetRTHandle* h,
										 const uint8_t* iap,
										 int32_t iapLength,
										 const uint8_t* firmware,
										 int32_t firmwareLength,
										 uint16_t firmwareCrc16,
										 uint32_t requestId)
	{
		const LogToHandle logTo(h);
		if (h == nullptr || iapLength <= 0 || firmwareLength <= 0)
			return -1;
		return h->interface.RequestFirmwareUpdate({iap, static_cast<size_t>(iapLength)},
												  {firmware, static_cast<size_t>(firmwareLength)},
												  firmwareCrc16,
												  requestId)
				   ? 0
				   : -1;
	}

	void DuetRT_RequestTransfer(DuetRTHandle* h)
	{
		const LogToHandle logTo(h);
		if (h != nullptr)
			h->interface.RequestTransfer();
	}

	// --- Inbound ---

	int32_t DuetRT_PeekEvent(DuetRTHandle* h, const uint8_t** data, int32_t* length)
	{
		const LogToHandle logTo(h);
		if (h == nullptr || data == nullptr || length == nullptr)
			return 0;
		const std::optional<Duet::Sbc::ByteSpan> record = h->interface.Inbound().Peek();
		if (!record.has_value())
		{
			return 0;
		}
		*data = record->data();
		*length = static_cast<int32_t>(record->size());
		return 1;
	}

	void DuetRT_ConsumeEvent(DuetRTHandle* h)
	{
		const LogToHandle logTo(h);
		if (h != nullptr && h->interface.Inbound().Consume())
		{
			Duet::Sbc::Activity::EventConsumed();
		}
	}

	int32_t DuetRT_WaitForEvent(DuetRTHandle* h, int32_t timeoutMs)
	{
		const LogToHandle logTo(h);
		if (h == nullptr)
			return 0;
		return h->interface.WaitForInbound(timeoutMs) ? 1 : 0;
	}

	// --- Diagnostics ---

	int32_t DuetRT_GetProtocolVersion(DuetRTHandle* h)
	{
		const LogToHandle logTo(h);
		return h != nullptr ? h->interface.Transfer().ProtocolVersion() : 0;
	}

	double DuetRT_GetMaxPinWaitMs(DuetRTHandle* h)
	{
		const LogToHandle logTo(h);
		return h != nullptr ? h->interface.Transfer().MaxPinWaitDurationMs() : 0.0;
	}

	double DuetRT_GetMaxFullTransferDelayMs(DuetRTHandle* h)
	{
		const LogToHandle logTo(h);
		return h != nullptr ? h->interface.Transfer().MaxFullTransferDelayMs() : 0.0;
	}

	int32_t DuetRT_GetTfrPinGlitches(DuetRTHandle* h)
	{
		const LogToHandle logTo(h);
		const auto* spi = (h != nullptr) ? dynamic_cast<const Duet::Sbc::SpiTransfer*>(&h->interface.Transfer()) : nullptr;
		return (spi != nullptr) ? spi->TfrPinGlitches() : 0;
	}

	int32_t DuetRT_GetMissedEdges(DuetRTHandle* h)
	{
		const LogToHandle logTo(h);
		const auto* spi = (h != nullptr) ? dynamic_cast<const Duet::Sbc::SpiTransfer*>(&h->interface.Transfer()) : nullptr;
		return (spi != nullptr) ? spi->MissedEdges() : 0;
	}

	int32_t DuetRT_GetResyncCount(DuetRTHandle* h)
	{
		const LogToHandle logTo(h);
		return h != nullptr ? h->interface.Transfer().ResyncCount() : 0;
	}

	uint64_t DuetRT_GetDroppedEvents(DuetRTHandle* h)
	{
		const LogToHandle logTo(h);
		return h != nullptr ? h->interface.Inbound().DroppedRecords() : 0;
	}

	int32_t DuetRT_MotionConfigure(DuetRTHandle* h, const void* config, int32_t length)
	{
		const LogToHandle logTo(h);
		if (h == nullptr || config == nullptr || length != (int32_t)sizeof(Duet::Sbc::Motion::MachineConfig))
		{
			return 0;
		}
		Duet::Sbc::Motion::MachineConfig copy{};
		std::memcpy(&copy, config, sizeof(copy));
		h->motion.Configure(copy);
		return 1;
	}

	int32_t DuetRT_MotionStart(DuetRTHandle* h, int32_t rtPriority)
	{
		const LogToHandle logTo(h);
		if (h == nullptr || !h->motion.Init())
		{
			return 0;
		}
		h->motion.Start(rtPriority);
		return 1;
	}

	void DuetRT_MotionStop(DuetRTHandle* h)
	{
		const LogToHandle logTo(h);
		if (h != nullptr)
		{
			h->motion.Stop();
		}
	}

	int32_t DuetRT_MotionCanAddMove(DuetRTHandle* h, int32_t ring)
	{
		const LogToHandle logTo(h);
		return (h != nullptr && ring >= 0 && h->motion.CanAddMove((unsigned int)ring)) ? 1 : 0;
	}

	// This is a C ABI, so the pointer/length pairs stay as they are. It is also the only place they
	// exist: each one is turned into a span here, once, and everything inside the library carries
	// the bound with the pointer from then on.

	int32_t DuetRT_MotionSubmitMove(DuetRTHandle* h, const void* moveParams, int32_t length)
	{
		const LogToHandle logTo(h);
		if (h == nullptr || moveParams == nullptr || length <= 0)
		{
			return 0;
		}
		return h->motion.SubmitMove({static_cast<const uint8_t*>(moveParams), (size_t)length}) ? 1 : 0;
	}

	int32_t DuetRT_MotionRequestStop(DuetRTHandle* h, int32_t kind)
	{
		const LogToHandle logTo(h);
		if (h == nullptr || kind < 0 || kind > 1)
		{
			return 0;
		}
		return h->motion.RequestStop(static_cast<DDARing::StopKind>(kind)) ? 1 : 0;
	}

	int32_t DuetRT_MotionGetFeedholdResult(DuetRTHandle* h,
										   uint32_t* sequenceOut,
										   uint32_t* firstPurgedMoveIdOut,
										   uint32_t* movesPurgedOut,
										   uint32_t* lastSurvivingMoveIdOut,
										   int32_t* stoppedOut,
										   int32_t* restEndpointsOut,
										   int32_t restEndpointCount)
	{
		const LogToHandle logTo(h);
		if (h == nullptr || sequenceOut == nullptr || firstPurgedMoveIdOut == nullptr
			|| movesPurgedOut == nullptr || lastSurvivingMoveIdOut == nullptr || stoppedOut == nullptr)
		{
			return 0;
		}

		const auto result = h->motion.GetFeedholdResult();
		*sequenceOut = result.sequence;
		*firstPurgedMoveIdOut = result.firstPurgedMoveId;
		*movesPurgedOut = result.movesPurged;
		*lastSurvivingMoveIdOut = result.lastSurvivingMoveId;
		*stoppedOut = result.stopped ? 1 : 0;
		if (restEndpointsOut != nullptr && restEndpointCount > 0)
		{
			const size_t toCopy = std::min((size_t)restEndpointCount, maxAxesPlusExtruders);
			std::memcpy(restEndpointsOut, result.restEndpoints, toCopy * sizeof(int32_t));
		}
		return 1;
	}

	int32_t DuetRT_MotionGetMotorPositions(DuetRTHandle* h, int32_t* stepsOut, int32_t count, uint32_t* whenTicks)
	{
		const LogToHandle logTo(h);
		if (h == nullptr || stepsOut == nullptr || count <= 0)
		{
			return 0;
		}
		return (int32_t)h->motion.GetMotorPositions({stepsOut, (size_t)count}, whenTicks);
	}

	int32_t DuetRT_MotionGetLivePositions(DuetRTHandle* h, int32_t* stepsOut, int32_t count, uint32_t* whenTicks)
	{
		const LogToHandle logTo(h);
		if (h == nullptr || stepsOut == nullptr || count <= 0)
		{
			return 0;
		}
		return (int32_t)h->motion.GetLivePositions({stepsOut, (size_t)count}, whenTicks);
	}

	int32_t DuetRT_MotionGetPositionAt(DuetRTHandle* h,
									   uint32_t moveId,
									   int32_t drive,
									   uint32_t whenTicks,
									   int32_t* stepsTakenOut,
									   int32_t* endpointOut)
	{
		const LogToHandle logTo(h);
		if (h == nullptr || drive < 0 || stepsTakenOut == nullptr || endpointOut == nullptr)
		{
			return 0;
		}

		const std::optional<Duet::Sbc::Motion::DriveLocation> location =
			h->motion.GetPositionAt(moveId, (size_t)drive, whenTicks);
		if (!location.has_value())
		{
			return 0;
		}
		*stepsTakenOut = location->stepsTaken;
		*endpointOut = location->endpoint;
		return 1;
	}

	int32_t DuetRT_MotionSetMotorPositions(DuetRTHandle* h, uint32_t driveMask, const int32_t* positions, int32_t count)
	{
		const LogToHandle logTo(h);
		if (h == nullptr || positions == nullptr || count <= 0)
		{
			return 0;
		}
		return h->motion.SetMotorPositions(driveMask, {positions, (size_t)count}) ? 1 : 0;
	}

	void DuetRT_MotionSetRingState(DuetRTHandle* h, int32_t ring, int32_t shouldStartMove, int32_t waitingForEmpty)
	{
		const LogToHandle logTo(h);
		if (h != nullptr && ring >= 0)
		{
			h->motion.SetRingState((unsigned int)ring, shouldStartMove != 0, waitingForEmpty != 0);
		}
	}

	uint32_t DuetRT_MotionGetScheduledMoves(DuetRTHandle* h, int32_t ring)
	{
		const LogToHandle logTo(h);
		return (h != nullptr && ring >= 0) ? h->motion.GetScheduledMoves((unsigned int)ring) : 0;
	}

	uint32_t DuetRT_MotionGetCompletedMoves(DuetRTHandle* h, int32_t ring)
	{
		const LogToHandle logTo(h);
		return (h != nullptr && ring >= 0) ? h->motion.GetCompletedMoves((unsigned int)ring) : 0;
	}

	uint32_t DuetRT_MotionGetSubmissionsDropped(DuetRTHandle* h)
	{
		const LogToHandle logTo(h);
		return (h != nullptr) ? h->motion.GetSubmissionsDropped() : 0;
	}

	uint32_t DuetRT_MotionGetForcedPositionsApplied(DuetRTHandle* h)
	{
		const LogToHandle logTo(h);
		return (h != nullptr) ? h->motion.GetForcedPositionsApplied() : 0;
	}

	int32_t DuetRT_MotionHasPendingSubmissions(DuetRTHandle* h)
	{
		const LogToHandle logTo(h);
		return (h != nullptr && h->motion.HasPendingSubmissions()) ? 1 : 0;
	}

	static_assert(DUET_REALTIME_CORE_MAX_RINGS == Duet::Sbc::Motion::maxRings,
				  "DUET_REALTIME_CORE_MAX_RINGS must match the number of rings the engine builds");

	void DuetRT_MotionGetStats(DuetRTHandle* h, DuetRTMotionStats* stats)
	{
		const LogToHandle logTo(h);
		if (stats == nullptr)
		{
			return;
		}

		// Zeroed rather than left alone when there is no handle, so a caller that reports before the
		// link is up sees nothing happening instead of whatever the stack held
		*stats = DuetRTMotionStats{};
		if (h == nullptr)
		{
			return;
		}

		const Duet::Sbc::MotionService::Stats source = h->motion.GetStats();
		stats->segmentsCreated = source.segmentsCreated;
		stats->movementDelayTicks = source.movementDelayTicks;
		stats->submissionsDropped = source.submissionsDropped;
		stats->forcedPositionsApplied = source.forcedPositionsApplied;
		stats->droppedSchedulePackets = source.droppedSchedulePackets;
		for (unsigned int i = 0; i < DUET_REALTIME_CORE_MAX_RINGS; ++i)
		{
			stats->rings[i].scheduledMoves = source.rings[i].scheduledMoves;
			stats->rings[i].completedMoves = source.rings[i].completedMoves;
			stats->rings[i].numLookaheadErrors = source.rings[i].numLookaheadErrors;
			stats->rings[i].numLookaheadUnderruns = source.rings[i].numLookaheadUnderruns;
			stats->rings[i].numNoMoveUnderruns = source.rings[i].numNoMoveUnderruns;
		}
	}

	void DuetRT_MotionResetStats(DuetRTHandle* h)
	{
		const LogToHandle logTo(h);
		if (h != nullptr)
		{
			h->motion.ResetStats();
		}
	}

	int32_t DuetRT_MotionSetDebugFlags(DuetRTHandle* h, int32_t module, uint32_t flags)
	{
		const LogToHandle logTo(h);
		if (h == nullptr || module < 0 || module >= static_cast<int32_t>(Module::NumModules))
		{
			return 0;
		}
		return h->motion.SetDebugFlags(static_cast<Module>(module), flags) ? 1 : 0;
	}

	uint32_t DuetRT_GetStepClockTicks(DuetRTHandle* h)
	{
		(void)h;					// the model is process-wide, like the clock it tracks
		return StepTimer::GetTimerTicks();
	}

	uint32_t DuetRT_GetMovementDelay(DuetRTHandle* h)
	{
		(void)h;					// as above
		return StepTimer::GetMovementDelay();
	}

	void DuetRT_PinLocalClock(int64_t ns)
	{
		Duet::Sbc::LocalClock::Pin(ns);
	}

	void DuetRT_UnpinLocalClock(void)
	{
		Duet::Sbc::LocalClock::Unpin();
	}

	void DuetRT_EnableActivityTracking(void)
	{
		Duet::Sbc::Activity::Enable();
	}

	int64_t DuetRT_GetPendingActivity(void)
	{
		return Duet::Sbc::Activity::Pending();
	}

	int32_t DuetRT_DescribeActivity(char* buffer, int32_t capacity)
	{
		try
		{
			const std::string description = Duet::Sbc::Activity::Describe();
			if (buffer != nullptr && capacity > 0)
			{
				const size_t length = std::min(description.size(), static_cast<size_t>(capacity) - 1);
				std::memcpy(buffer, description.data(), length);
				buffer[length] = '\0';
			}
			return static_cast<int32_t>(description.size() + 1);
		}
		catch (...)
		{
			return 0;
		}
	}

	int64_t DuetRT_GetParkedElsewhere(void)
	{
		return Duet::Sbc::Activity::ParkedElsewhere();
	}

	void DuetRT_ActivityThreadStarted(void)
	{
		Duet::Sbc::Activity::ThreadStarted();
	}

	void DuetRT_ActivityThreadStopped(void)
	{
		Duet::Sbc::Activity::ThreadStopped();
	}

	int32_t DuetRT_EmulatorGetCounts(uint32_t* framesSent, uint32_t* framesReceived)
	{
		const std::shared_ptr<Duet::Sbc::Emulator::EmulatorLink> link = Duet::Sbc::Emulator::EmulatorLink::Current();
		if (link == nullptr || framesSent == nullptr || framesReceived == nullptr)
		{
			return 0;
		}
		*framesSent = link->FramesSent();
		*framesReceived = link->FramesReceived();
		return 1;
	}

	int32_t DuetRT_EmulatorNextFrameTime(int64_t* ns)
	{
		const std::shared_ptr<Duet::Sbc::Emulator::EmulatorLink> link = Duet::Sbc::Emulator::EmulatorLink::Current();
		return (link != nullptr && ns != nullptr && link->NextFrameTime(*ns)) ? 1 : 0;
	}

	int32_t DuetRT_EmulatorReleaseFrame(void)
	{
		const std::shared_ptr<Duet::Sbc::Emulator::EmulatorLink> link = Duet::Sbc::Emulator::EmulatorLink::Current();
		return (link != nullptr && link->ReleaseFrame()) ? 1 : 0;
	}

	void DuetRT_GetClockStats(DuetRTHandle* h, DuetRTClockStats* stats)
	{
		(void)h;
		if (stats == nullptr)
		{
			return;
		}
		const StepTimer::ClockStats source = StepTimer::GetClockStats();
		stats->driftPpm = source.driftPpm;
		stats->numSamples = source.numSamples;
		stats->peakResidualNs = source.peakResidualNs;
		stats->numBackwardClamps = source.numBackwardClamps;
		stats->numRejectedSamples = source.numRejectedSamples;
		stats->synced = source.synced ? 1 : 0;
	}

	// Without LogToHandle, because the link it would log to is destroyed part-way through
	void DuetRT_Destroy(DuetRTHandle* h)
	{
		delete h;
	}

} // extern "C"
