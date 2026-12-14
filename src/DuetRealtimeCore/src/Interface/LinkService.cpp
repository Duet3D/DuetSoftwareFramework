#include <Interface/LinkService.h>

#include <Motion/StepTimer.h>
#include <Platform/Activity.h>
#include <Platform/LocalClock.h>
#include <Platform/ProcessHelpers.h>

#include <poll.h>
#include <sys/eventfd.h>
#include <unistd.h>

#include <algorithm>
#include <array>
#include <cinttypes>
#include <cstdio>
#include <cstring>

namespace Duet::Sbc
{

	namespace
	{

		// Ring capacities. The inbound ring must absorb a burst of incoming packets even if the managed
		// dispatcher is briefly descheduled, so it is sized well beyond a single full transfer.
		constexpr size_t kInboundCapacity = 256 * 1024;

		// Room in the inbound ring that debug lines may not take, so that motion events, controller
		// messages and CAN responses still fit when M111 output outruns the dispatcher
		constexpr size_t kInboundDebugReserve = kInboundCapacity / 4;
		constexpr size_t kOutboundCapacity = 128 * 1024;

		// Flatten a wire reading into the three floats the event carries. Copied field by field
		// rather than memcpy'd so the order the managed side reads them back in is stated here.
		void CopyMinCurMax(float (&dst)[3], const proto::MinCurMaxValues& src)
		{
			dst[0] = src.minimum;
			dst[1] = src.current;
			dst[2] = src.maximum;
		}

	} // namespace

	LinkService::LinkService(const Config& config, std::unique_ptr<Transport> transport)
		: m_config(config)
		, m_transport(std::move(transport))
		, m_inbound(kInboundCapacity)
		, m_outbound(kOutboundCapacity)
		, m_inboundEventFd(::eventfd(0, EFD_NONBLOCK | EFD_CLOEXEC))
	{
		// Route the transfer engine's internal recovery reporting into the inbound ring
		m_transport->SetLogCallback([this](std::string_view message) { PostLog(LogLevel::Warning, message); });
		m_transport->SetConnectionLostCallback(
			[this](std::string_view reason)
			{
				m_wasConnected = false;
				DropOutgoing();
				InboundEventHeader header{};
				header.type = static_cast<uint16_t>(InboundEventType::ConnectionLost);
				PostEvent(InboundEventType::ConnectionLost, AsBytes(header), AsBytes(reason.data(), reason.size()));
			});
		(void)InstallLogSink(this);
	}

	LinkService::~LinkService()
	{
		RemoveLogSink(this);
		Stop();
		// The events nobody will consume any more are no longer pending
		while (m_inbound.Peek().has_value() && m_inbound.Consume())
		{
			Activity::EventConsumed();
		}
		if (m_inboundEventFd >= 0)
		{
			::close(m_inboundEventFd);
			m_inboundEventFd = -1;
		}
	}

	bool LinkService::WaitForInbound(int timeoutMs)
	{
		if (!m_inbound.IsEmpty())
		{
			return true;
		}
		if (m_inboundEventFd < 0 || m_stop.load(std::memory_order_relaxed))
		{
			return !m_inbound.IsEmpty();
		}

		// Announce that we are parking, then re-check: without this re-check an event posted between the
		// IsEmpty() above and the poll() below would leave us blocked until the timeout.
		m_consumerWaiting.store(true, std::memory_order_seq_cst);
		if (!m_inbound.IsEmpty())
		{
			m_consumerWaiting.store(false, std::memory_order_relaxed);
			return true;
		}

		pollfd pfd{m_inboundEventFd, POLLIN, 0};
		{
			const Activity::WaitingOn waiting({&pfd, 1});
			::poll(&pfd, 1, timeoutMs);
		}
		m_consumerWaiting.store(false, std::memory_order_relaxed);

		uint64_t value = 0;
		while (::read(m_inboundEventFd, &value, sizeof(value)) > 0)
		{
		}
		return !m_inbound.IsEmpty();
	}

	void LinkService::Connect()
	{
		m_transport->Connect();
	}

	void LinkService::Start()
	{
		m_stop.store(false, std::memory_order_relaxed);
		m_thread = std::thread([this] {
			NameCurrentThread("DuetRT link");
			const ThreadLogSink logTo(*this);
			Execute();
		});
	}

	void LinkService::Stop()
	{
		if (m_stop.exchange(true))
		{
			return;
		}
		m_transport->Stop();

		// Release a consumer parked in WaitForInbound so shutdown is prompt
		if (m_inboundEventFd >= 0)
		{
			const uint64_t one = 1;
			[[maybe_unused]] const ssize_t n = ::write(m_inboundEventFd, &one, sizeof(one));
		}

		if (m_thread.joinable())
		{
			m_thread.join();
		}
	}

	void LinkService::MarkRequest()
	{
		int64_t expected = 0;
		// Only the first request since the last completed transfer sets the timestamp
		m_pendingRequestNs.compare_exchange_strong(expected, LocalClock::NowNs(), std::memory_order_relaxed);
	}

	void LinkService::RequestTransfer()
	{
		MarkRequest();
		m_transport->RequestTransfer();
	}

	// ---------------------------------------------------------------------------
	// Outbound queueing (caller threads)
	// ---------------------------------------------------------------------------
	uint32_t LinkService::QueueMessage(uint32_t messageFlags, std::string_view message)
	{
		MessageCommand cmd{};
		cmd.header.type = static_cast<uint16_t>(OutboundCommandType::Message);
		cmd.flags = messageFlags;

		const ByteSpan fragments[2] = {AsBytes(cmd), AsBytes(message.data(), message.size())};
		if (!m_outbound.WriteScattered(fragments))
		{
			return 0;
		}
		const uint32_t seq = ++m_queuedSeq;
		RequestTransfer();
		return seq;
	}

	uint32_t LinkService::QueueCanMessage(uint16_t txToken,
									   uint16_t msgType,
									   uint16_t replyType,
									   uint8_t dstAddress,
									   bool isResponse,
									   ByteSpan payload)
	{
		CanMessageCommand cmd{};
		cmd.header.type = static_cast<uint16_t>(OutboundCommandType::CanMessage);
		cmd.txToken = txToken;
		cmd.msgType = msgType;
		cmd.replyType = replyType;
		cmd.dstAddress = dstAddress;
		cmd.isResponse = isResponse ? 1 : 0;

		const ByteSpan fragments[2] = {AsBytes(cmd), payload};
		if (!m_outbound.WriteScattered(fragments))
		{
			return 0;
		}
		const uint32_t seq = ++m_queuedSeq;
		RequestTransfer();
		return seq;
	}

	bool LinkService::OutboundHasHeadroom() const
	{
		// Enough room for several full moves. Preparation stops here rather than at the point where
		// a write is actually refused: a move that is dropped after its predecessor has been
		// scheduled leaves a gap the boards execute as a stop and a restart.
		static constexpr size_t kScheduleMoveHeadroom =
			8 * (sizeof(OutboundCommandHeader) + sizeof(proto::ScheduleMoveHeader)
				 + (proto::MaxScheduleMoveDrivers * sizeof(proto::ScheduleMoveDriver)));
		return m_outbound.BytesFree() >= kScheduleMoveHeadroom;
	}

	void LinkService::PostEventFromOtherThread(InboundEventType type, ByteSpan header, ByteSpan tail)
	{
		(void)PostEvent(type, header, tail);
	}

	uint32_t LinkService::QueueScheduleMove(std::span<const uint8_t> packet)
	{
		OutboundCommandHeader header{};
		header.type = static_cast<uint16_t>(OutboundCommandType::ScheduleMove);

		const ByteSpan fragments[2] = {AsBytes(header), packet};
		if (!m_outbound.WriteScattered(fragments))
		{
			return 0;
		}
		const uint32_t seq = ++m_queuedSeq;
		RequestTransfer();
		return seq;
	}

	uint32_t LinkService::QueueEnableCan(bool enable, uint32_t requestId)
	{
		EnableCanCommand cmd{};
		cmd.header.type = static_cast<uint16_t>(OutboundCommandType::EnableCan);
		cmd.requestId = requestId;
		cmd.enable = enable ? 1 : 0;
		if (!m_outbound.Write(AsBytes(cmd)))
		{
			return 0;
		}
		const uint32_t seq = ++m_queuedSeq;
		RequestTransfer();
		return seq;
	}

	void LinkService::RequestEmergencyStop(uint32_t requestId)
	{
		// Latched rather than queued: an e-stop must not be lost because the transfer buffer was full, and
		// must not queue up behind ordinary traffic
		m_emergencyStopRequestId.store(requestId, std::memory_order_relaxed);
		m_pendingEmergencyStop.store(true, std::memory_order_release);
		RequestTransfer();
	}

	void LinkService::RequestReset(uint32_t requestId)
	{
		m_resetRequestId.store(requestId, std::memory_order_relaxed);
		m_pendingReset.store(true, std::memory_order_release);
		RequestTransfer();
	}

	bool LinkService::RequestFirmwareUpdate(ByteSpan iap,
											 ByteSpan firmware,
											 uint16_t firmwareCrc16,
											 uint32_t requestId)
	{
		if (iap.empty() || firmware.empty())
		{
			return false;
		}

		{
			const std::lock_guard<std::mutex> lock(m_firmwareMutex);
			if (m_pendingFirmwareUpdate.load(std::memory_order_acquire))
			{
				return false;
			}
			m_iap = iap;
			m_firmware = firmware;
			m_firmwareCrc16 = firmwareCrc16;
			m_firmwareRequestId = requestId;
			m_pendingFirmwareUpdate.store(true, std::memory_order_release);
		}
		RequestTransfer();
		return true;
	}

	// ---------------------------------------------------------------------------
	// Inbound event helpers (interface thread only)
	// ---------------------------------------------------------------------------
	bool LinkService::PostEvent(InboundEventType type, ByteSpan header, ByteSpan tail, size_t keepFree)
	{
		// The caller has already filled in the type; this just performs the scattered write
		(void)type;
		const ByteSpan fragments[2] = {header, tail};
		// Counted until the managed dispatcher consumes it (DuetRT_ConsumeEvent), from before the write
		// so that the dispatcher cannot consume it first
		Activity::EventPosted();
		const bool written = m_inbound.WriteScattered(fragments, keepFree);
		if (!written)
		{
			Activity::EventConsumed();
		}

		// Wake a parked consumer. Skipped entirely while the dispatcher is keeping up, so the real-time
		// thread does not pay for a syscall on the hot path.
		if (m_consumerWaiting.load(std::memory_order_seq_cst) && m_inboundEventFd >= 0)
		{
			const uint64_t one = 1;
			[[maybe_unused]] const ssize_t n = ::write(m_inboundEventFd, &one, sizeof(one));
		}
		return written;
	}

	void LinkService::PostLog(LogLevel level, std::string_view text)
	{
		LogEvent event{};
		event.header.type = static_cast<uint16_t>(InboundEventType::Log);
		event.level = static_cast<uint8_t>(level);
		PostEvent(InboundEventType::Log, AsBytes(event), AsBytes(text.data(), text.size()));
	}

	void LinkService::WriteLine(LogLevel level, std::string_view line) noexcept
	{
		LogEvent event{};
		event.header.type = static_cast<uint16_t>(InboundEventType::Log);
		event.level = static_cast<uint8_t>(level);
		if (level >= LogLevel::Warning)
		{
			(void)PostEvent(InboundEventType::Log, AsBytes(event), AsBytes(line.data(), line.size()));
			return;
		}

		// Debug output is what M111 turns on, and there can be a great deal of it: it gives way to
		// everything else rather than crowding it out of the ring. The report of what was dropped is
		// held to the same reserve, or each refused line would take some of the reserve with its report
		const uint32_t dropped = m_droppedDebugLines.exchange(0, std::memory_order_relaxed);
		if (dropped != 0)
		{
			std::array<char, 96> notice{};
			const int length = std::snprintf(notice.data(), notice.size(),
											 "%" PRIu32 " debug line(s) dropped because DuetControlServer was not keeping up",
											 dropped);
			LogEvent noticeEvent = event;
			noticeEvent.level = static_cast<uint8_t>(LogLevel::Warning);
			if (!PostEvent(InboundEventType::Log, AsBytes(noticeEvent),
						   AsBytes(notice.data(), static_cast<size_t>(std::clamp(length, 0, static_cast<int>(notice.size()) - 1))),
						   kInboundDebugReserve))
			{
				m_droppedDebugLines.fetch_add(dropped + 1, std::memory_order_relaxed);
				return;
			}
		}
		if (!PostEvent(InboundEventType::Log, AsBytes(event), AsBytes(line.data(), line.size()), kInboundDebugReserve))
		{
			m_droppedDebugLines.fetch_add(1, std::memory_order_relaxed);
		}
	}

	void LinkService::CompleteRequest(uint32_t requestId, RequestResult result, std::string_view error)
	{
		if (requestId == kNoRequestId)
		{
			return;
		}
		RequestCompletedEvent event{};
		event.header.type = static_cast<uint16_t>(InboundEventType::RequestCompleted);
		event.requestId = requestId;
		event.result = static_cast<uint8_t>(result);
		PostEvent(InboundEventType::RequestCompleted, AsBytes(event), AsBytes(error.data(), error.size()));
	}

	// ---------------------------------------------------------------------------
	// The transfer loop (LinkService.cs Execute)
	// ---------------------------------------------------------------------------
	void LinkService::Execute()
	{
		const Activity::Running running;

		// Pin and prioritise the transfer thread. This is the whole reason the loop lives in C++: it can
		// hold SCHED_FIFO on an isolated core without a managed runtime scheduling anything onto it.
		if (m_config.isolateInterfaceThread && IsRaspberryPi())
		{
			PinCurrentThreadToCore(m_config.isolatedCoreId);
			if (m_config.useRealtimeScheduling)
			{
				SetCurrentThreadRealtimePriority(m_config.interfaceRtPriority);
			}
		}

		// The initial Connect() already completed a transfer, so report the link as up before looping
		if (m_transport->IsConnected() && !m_wasConnected)
		{
			m_wasConnected = true;
			ConnectionEstablishedEvent event{};
			event.header.type = static_cast<uint16_t>(InboundEventType::ConnectionEstablished);
			event.protocolVersion = static_cast<uint16_t>(m_transport->ProtocolVersion());
			PostEvent(InboundEventType::ConnectionEstablished, AsBytes(event));
		}

		while (!m_stop.load(std::memory_order_relaxed))
		{
			// The whole loop body is guarded so that any error -- a transfer failure the transfer engine
			// could not resolve, a malformed incoming packet, an I/O error -- results in an automatic
			// resync rather than terminating the thread.
			try
			{
				// A staged firmware update takes the loop over completely for its duration
				if (m_pendingFirmwareUpdate.load(std::memory_order_acquire))
				{
					PerformFirmwareUpdate();
					continue;
				}

				// Report a controller reset so the caller can invalidate its pending resources
				const bool hadReset = m_transport->HadReset();
				if (hadReset)
				{
					// A reboot the link never timed out over: nothing dropped what was queued for the
					// board that went away, and it was composed for a machine that no longer exists
					DropOutgoing();

					// The controller answering now is not the one the connection was established
					// with, so that connection has ended whether or not a transfer ever failed.
					// Saying so here is what puts a ConnectionEstablished after every reset,
					// including one too quick for the connection timeout to have seen an outage
					m_wasConnected = false;

					InboundEventHeader header{};
					header.type = static_cast<uint16_t>(InboundEventType::ControllerReset);
					PostEvent(InboundEventType::ControllerReset, AsBytes(header));
				}

				// Then that the link is up, in that order: a reset belongs to the outage that is ending,
				// and a reader told the link is back first would apply it to the connection that follows
				if (m_transport->IsConnected() && !m_wasConnected)
				{
					m_wasConnected = true;
					ConnectionEstablishedEvent event{};
					event.header.type = static_cast<uint16_t>(InboundEventType::ConnectionEstablished);
					event.protocolVersion = static_cast<uint16_t>(m_transport->ProtocolVersion());
					event.hadReset = hadReset ? 1 : 0;
					PostEvent(InboundEventType::ConnectionEstablished, AsBytes(event));
				}

				// Process incoming packets from the previous transfer
				const int packets = m_transport->PacketsToRead();
				for (int i = 0; i < packets; i++)
				{
					proto::PacketHeader packet{};
					if (!m_transport->ReadNextPacket(packet))
					{
						break;
					}
					ProcessPacket(packet);
				}

				// Stage outgoing data and wait until there is a reason to perform another transfer. Data
				// is (re-)staged before every decision so that data queued while idle is sent in the next
				// transfer without triggering an empty one either before or after it.
				do
				{
					StageOutgoing();
				} while (!m_transport->WaitForTransferReason());

				if (m_stop.load(std::memory_order_relaxed))
				{
					break;
				}

				// Do another full SPI transfer. This recovers from transfer errors internally and only
				// throws TransferTimeout to unwind on stop.
				m_transport->PerformFullTransfer();

				// Everything staged into the transfer that has just completed is now the controller's
				PostOutboundSeq(InboundEventType::OutboundDelivered, m_stagedSeq);

				if (const std::optional<MasterClockSample> sample = m_transport->RxMasterClockSample())
				{
					StepTimer::RecordMasterClockSample(sample->masterTicks, sample->localNs);
				}

				// The controller reports its movement delay as a total, not a change
				StepTimer::RaiseMovementDelayTo(m_transport->RxHiccupTime());

				// Report jitter for a served request, if any
				const int64_t requestNs = m_pendingRequestNs.exchange(0, std::memory_order_relaxed);
				if (requestNs != 0 && m_onRequestServed)
				{
					m_onRequestServed(LocalClock::NowNs() - requestNs);
				}
			}
			catch (const TransferTimeout&)
			{
				if (m_stop.load(std::memory_order_relaxed))
				{
					break;
				}
				// Reconnection is handled inside PerformFullTransfer; just loop again
			}
			catch (const std::exception& e)
			{
				if (m_stop.load(std::memory_order_relaxed))
				{
					break;
				}
				const std::string message = std::string("Recovering from error in interface loop: ") + e.what();
				PostLog(LogLevel::Error, message);
				// Force a clean handshake on the next iteration
				m_transport->ResetConnection();
			}
		}
	}

	// ---------------------------------------------------------------------------
	// Staging outgoing data (LinkService.cs, the do/while around WaitForTransferReason)
	// ---------------------------------------------------------------------------
	void LinkService::StageOutgoing()
	{
		// Emergency stop first: it is unconditional and invalidates everything else
		if (m_pendingEmergencyStop.load(std::memory_order_acquire))
		{
			if (m_transport->WriteEmergencyStop())
			{
				m_pendingEmergencyStop.store(false, std::memory_order_release);
				CompleteRequest(m_emergencyStopRequestId.exchange(kNoRequestId, std::memory_order_relaxed),
								RequestResult::Success);
				PostLog(LogLevel::Warning, "Emergency stop");
			}
			// An e-stop drops everything that was queued behind it
			return;
		}

		// Firmware reset: like the e-stop this clears the transfer buffer, so nothing else is staged
		if (m_pendingReset.load(std::memory_order_acquire))
		{
			if (m_transport->WriteReset())
			{
				m_pendingReset.store(false, std::memory_order_release);
				CompleteRequest(m_resetRequestId.exchange(kNoRequestId, std::memory_order_relaxed),
								RequestResult::Success);
				PostLog(LogLevel::Warning, "Resetting controller");
			}
			return;
		}

		// Drain queued commands until the transfer buffer is full. A command that does not fit is left in
		// the ring and retried on the next iteration, so ordering is preserved.
		while (const std::optional<ByteSpan> peeked = m_outbound.Peek())
		{
			const ByteSpan bytes = *peeked;
			if (bytes.size() < sizeof(OutboundCommandHeader))
			{
				// Malformed record; drop it rather than wedging the ring
				m_outbound.Consume();
				continue;
			}

			OutboundCommandHeader header{};
			std::memcpy(&header, bytes.data(), sizeof(header));

			// The cases below decode fixed-size command headers out of the record, which is pointer
			// work either way. What the span buys is that these two now provably describe the same
			// bytes, rather than being a pointer and a length that were filled in separately.
			const uint8_t* const record = bytes.data();
			const size_t length = bytes.size();

			const ByteSpan tailSpan = bytes.subspan(sizeof(OutboundCommandHeader));
			const uint8_t* tail = tailSpan.data();
			const size_t tailLength = tailSpan.size();
			bool written = false;

			switch (static_cast<OutboundCommandType>(header.type))
			{
			case OutboundCommandType::Message:
			{
				if (length < sizeof(MessageCommand))
				{
					m_outbound.Consume();
					continue;
				}
				MessageCommand cmd{};
				std::memcpy(&cmd, record, sizeof(cmd));
				const char* text = reinterpret_cast<const char*>(record) + sizeof(MessageCommand);
				const size_t textLength = length - sizeof(MessageCommand);
				written = m_transport->WriteMessage(cmd.flags, std::string_view(text, textLength));
				break;
			}
			case OutboundCommandType::CanMessage:
			{
				if (length < sizeof(CanMessageCommand))
				{
					m_outbound.Consume();
					continue;
				}
				CanMessageCommand cmd{};
				std::memcpy(&cmd, record, sizeof(cmd));
				written = m_transport->WriteCanMessage(cmd.txToken,
													 cmd.msgType,
													 cmd.replyType,
													 cmd.dstAddress,
													 cmd.isResponse != 0,
													 bytes.subspan(sizeof(CanMessageCommand)));
				break;
			}
			case OutboundCommandType::ScheduleMove:
			{
				written = m_transport->WriteScheduleMove(tailSpan);
				break;
			}
			case OutboundCommandType::EnableCan:
			{
				if (length < sizeof(EnableCanCommand))
				{
					m_outbound.Consume();
					continue;
				}
				EnableCanCommand cmd{};
				std::memcpy(&cmd, record, sizeof(cmd));
				written = m_transport->WriteEnableCan(cmd.enable != 0);
				if (written)
				{
					CompleteRequest(cmd.requestId, RequestResult::Success);
				}
				break;
			}
			default:
				// Unknown command; drop it
				(void)tail;
				(void)tailLength;
				m_outbound.Consume();
				continue;
			}

			if (!written)
			{
				// Transfer buffer is full: leave this command queued and try again next time
				break;
			}
			m_outbound.Consume();
			++m_stagedSeq;
		}
	}

	// Abandon the commands queued for a controller that is not there. Called when the link drops, from
	// the interface thread, so this does not race with StageOutgoing.
	void LinkService::DropOutgoing()
	{
		unsigned int dropped = 0;
		while (const std::optional<ByteSpan> peeked = m_outbound.Peek())
		{
			const ByteSpan bytes = *peeked;
			if (bytes.size() >= sizeof(OutboundCommandHeader))
			{
				OutboundCommandHeader header{};
				std::memcpy(&header, bytes.data(), sizeof(header));

				// A command that someone is waiting on is failed rather than merely forgotten. The rest
				// carry no way to say so yet
				if (static_cast<OutboundCommandType>(header.type) == OutboundCommandType::EnableCan &&
					bytes.size() >= sizeof(EnableCanCommand))
				{
					EnableCanCommand cmd{};
					std::memcpy(&cmd, bytes.data(), sizeof(cmd));
					CompleteRequest(cmd.requestId, RequestResult::Cancelled);
				}
			}
			m_outbound.Consume();
			++dropped;
		}

		if (dropped != 0)
		{
			// Said rather than counted silently: a queue that empties itself on an outage looks from
			// the outside exactly like one that delivered everything
			PostLog(LogLevel::Warning, "Dropped " + std::to_string(dropped) + " queued command(s) for the controller");
		}

		// Everything queued is now accounted for: what was staged into a transfer that never completed
		// is as lost as what never left the ring, and the caller waiting on either needs telling
		m_stagedSeq = m_queuedSeq.load(std::memory_order_relaxed);
		PostOutboundSeq(InboundEventType::OutboundDropped, m_stagedSeq);
	}

	// Report how far the outbound queue has got, skipping a report that says nothing new
	void LinkService::PostOutboundSeq(InboundEventType type, uint32_t sequenceNumber)
	{
		if (sequenceNumber == m_reportedSeq)
		{
			return;
		}
		m_reportedSeq = sequenceNumber;

		OutboundSeqEvent event{};
		event.header.type = static_cast<uint16_t>(type);
		event.sequenceNumber = sequenceNumber;
		PostEvent(type, AsBytes(event));
	}

	// ---------------------------------------------------------------------------
	// Incoming packets (LinkService.cs ProcessPacket)
	// ---------------------------------------------------------------------------
	void LinkService::ProcessPacket(const proto::PacketHeader& packet)
	{
		const ByteSpan data = m_transport->PacketData();

		switch (static_cast<proto::FirmwareRequest>(packet.request))
		{
		case proto::FirmwareRequest::ResendPacket:
		{
			proto::SbcRequest sbcRequest{};
			m_transport->ResendPacket(packet, sbcRequest);
			break;
		}
		case proto::FirmwareRequest::CodeBufferUpdate:
		{
			if (data.size() < sizeof(proto::CodeBufferUpdateHeader))
			{
				break;
			}
			proto::CodeBufferUpdateHeader header{};
			std::memcpy(&header, data.data(), sizeof(header));

			CodeBufferEvent event{};
			event.header.type = static_cast<uint16_t>(InboundEventType::CodeBufferUpdate);
			event.bufferSpace = header.bufferSpace;
			PostEvent(InboundEventType::CodeBufferUpdate, AsBytes(event));
			break;
		}
		case proto::FirmwareRequest::Message:
		{
			if (data.size() < sizeof(proto::MessageHeader))
			{
				break;
			}
			proto::MessageHeader header{};
			std::memcpy(&header, data.data(), sizeof(header));
			if (data.size() < sizeof(header) + header.length)
			{
				PostLog(LogLevel::Error, "Discarded a message that does not carry the text it claims");
				break;
			}

			MessageEvent event{};
			event.header.type = static_cast<uint16_t>(InboundEventType::Message);
			event.flags = header.messageType;
			PostEvent(InboundEventType::Message, AsBytes(event), data.subspan(sizeof(header), header.length));
			break;
		}
		case proto::FirmwareRequest::CANResponse:
		{
			if (data.size() < sizeof(proto::CanResponseHeader))
			{
				break;
			}
			proto::CanResponseHeader header{};
			std::memcpy(&header, data.data(), sizeof(header));
			if (data.size() < sizeof(header) + header.dataLength)
			{
				PostLog(LogLevel::Error, "Discarded a CAN response that does not carry the payload it claims");
				break;
			}

			CanResponseEvent event{};
			event.header.type = static_cast<uint16_t>(InboundEventType::CanResponse);
			event.txToken = header.txToken;
			event.msgType = header.msgType;
			event.dataLength = header.dataLength;
			event.srcAddress = header.srcAddress;
			event.flags = header.flags;
			event.status = header.status;
			PostEvent(InboundEventType::CanResponse, AsBytes(event), data.subspan(sizeof(header), header.dataLength));
			break;
		}
		case proto::FirmwareRequest::BoardInfo:
		{
			if (data.size() < sizeof(proto::BoardInfoHeader))
			{
				PostLog(LogLevel::Error, "Discarded a truncated board info report");
				break;
			}
			proto::BoardInfoHeader header{};
			std::memcpy(&header, data.data(), sizeof(header));

			size_t textLength = 0;
			for (const uint8_t length : header.textLengths)
			{
				textLength += length;
			}
			if (data.size() < sizeof(header) + textLength)
			{
				PostLog(LogLevel::Error, "Discarded a board info report that does not carry the text it claims");
				break;
			}

			BoardInfoEvent event{};
			event.header.type = static_cast<uint16_t>(InboundEventType::BoardInfo);
			std::memcpy(event.uniqueId, header.uniqueId, sizeof(event.uniqueId));
			event.hasUniqueId = header.hasUniqueId;
			std::memcpy(event.textLengths, header.textLengths, sizeof(event.textLengths));
			PostEvent(InboundEventType::BoardInfo, AsBytes(event), data.subspan(sizeof(header), textLength));
			break;
		}
		case proto::FirmwareRequest::BoardStatus:
		{
			if (data.size() < sizeof(proto::BoardStatusHeader))
			{
				PostLog(LogLevel::Error, "Discarded a truncated board status report");
				break;
			}
			proto::BoardStatusHeader header{};
			std::memcpy(&header, data.data(), sizeof(header));

			BoardStatusEvent event{};
			event.header.type = static_cast<uint16_t>(InboundEventType::BoardStatus);
			event.neverUsedRam = header.neverUsedRam;
			CopyMinCurMax(event.mcuTemp, header.mcuTemp);
			CopyMinCurMax(event.vIn, header.vIn);
			CopyMinCurMax(event.v12, header.v12);
			event.hasMcuTemp = header.hasMcuTemp;
			event.hasVin = header.hasVin;
			event.hasV12 = header.hasV12;
			PostEvent(InboundEventType::BoardStatus, AsBytes(event));
			break;
		}
		case proto::FirmwareRequest::CanMessageSent:
		{
			if (data.size() < sizeof(proto::CanMessageSentHeader))
			{
				break;
			}
			proto::CanMessageSentHeader header{};
			std::memcpy(&header, data.data(), sizeof(header));

			const size_t entriesLength = header.count * sizeof(proto::CanMessageSentEntry);
			if (data.size() < sizeof(header) + entriesLength)
			{
				break;
			}

			CanMessagesSentEvent event{};
			event.header.type = static_cast<uint16_t>(InboundEventType::CanMessagesSent);
			event.count = header.count;
			PostEvent(InboundEventType::CanMessagesSent, AsBytes(event), data.subspan(sizeof(header), entriesLength));
			break;
		}
		case proto::FirmwareRequest::MotionStopped:
		{
			// Every way of not acting on this is reported. A stop that is dropped here leaves the
			// machine believing a move that was cut short ran to its end, which shows up much later
			// as a homing offset and points at everything except the packet that went missing
			if (data.size() < sizeof(proto::MotionStoppedHeader))
			{
				PostLog(LogLevel::Error, "Discarded a truncated motion-stopped report");
				break;
			}
			proto::MotionStoppedHeader header{};
			std::memcpy(&header, data.data(), sizeof(header));

			const size_t driversBytes = header.numDrivers * sizeof(proto::MotionStoppedDriver);
			if (data.size() < sizeof(header) + driversBytes ||
				header.numDrivers > proto::MaxMotionStoppedDrivers)
			{
				PostLog(LogLevel::Error, "Discarded a motion-stopped report that does not carry the drivers it claims");
				break;
			}

			proto::MotionStoppedDriver drivers[proto::MaxMotionStoppedDrivers];
			std::memcpy(drivers, data.subspan(sizeof(header)).data(), driversBytes);
			if (!m_onMotionStopped)
			{
				PostLog(LogLevel::Error, "A move was stopped by an endstop with nothing listening for it");
				break;
			}
			m_onMotionStopped(header.whenTriggered, header.moveId, std::span{drivers, header.numDrivers});
			break;
		}
		default:
		{
			// Unrecognised request: hand the raw bytes up so the caller can dump them for diagnostics
			MalformedPacketEvent event{};
			event.header.type = static_cast<uint16_t>(InboundEventType::MalformedPacket);
			event.packetId = packet.id;
			event.request = packet.request;
			event.length = packet.length;
			event.offset = static_cast<uint16_t>(m_transport->RxPointer());
			PostEvent(InboundEventType::MalformedPacket, AsBytes(event), data);
			break;
		}
		}
	}

	// ---------------------------------------------------------------------------
	// Firmware update (LinkService.cs PerformFirmwareUpdate)
	// ---------------------------------------------------------------------------
	void LinkService::PerformFirmwareUpdate()
	{
		ByteSpan iap;
		ByteSpan firmware;
		uint16_t crc16 = 0;
		uint32_t requestId = 0;
		{
			const std::lock_guard<std::mutex> lock(m_firmwareMutex);
			iap = m_iap;
			firmware = m_firmware;
			crc16 = m_firmwareCrc16;
			requestId = m_firmwareRequestId;
		}

		auto finish = [&](RequestResult result, std::string_view error)
		{
			{
				const std::lock_guard<std::mutex> lock(m_firmwareMutex);
				m_iap = {};
				m_firmware = {};
				m_firmwareRequestId = kNoRequestId;
				m_pendingFirmwareUpdate.store(false, std::memory_order_release);
			}
			CompleteRequest(requestId, result, error);
		};

		try
		{
			// Send the IAP binary. Cancellation is safe at this stage.
			PostLog(LogLevel::Info, "Sending IAP binary");
			for (size_t offset = 0; offset < iap.size();)
			{
				const size_t chunk = std::min(proto::IapSegmentSize, iap.size() - offset);
				if (!m_transport->WriteIapSegment(iap.subspan(offset, chunk)))
				{
					break;
				}
				offset += chunk;
			}

			// Start the IAP binary. This is the point of no return: after this the board is running IAP
			// and the firmware transfer must complete or the board will need manual recovery.
			m_transport->StartIap();

			// From here on a stop request is not honoured for the data transfer -- interrupting a
			// flash-in-progress would brick the board. Only the retry boundary checks for shutdown.
			int numRetries = 0;
			bool verified = false;
			do
			{
				if (numRetries != 0)
				{
					if (m_stop.load(std::memory_order_relaxed))
					{
						finish(RequestResult::Failed,
							   "Firmware update cancelled during retry. The board may need manual recovery.");
						return;
					}
					PostLog(LogLevel::Error, "Firmware checksum verification failed");
				}

				PostLog(LogLevel::Info, "Updating RepRapFirmware");
				for (size_t offset = 0; offset < firmware.size();)
				{
					const size_t chunk = std::min(proto::FirmwareSegmentSize, firmware.size() - offset);
					if (!m_transport->FlashFirmwareSegment(firmware.subspan(offset, chunk)))
					{
						break;
					}
					offset += chunk;
				}

				PostLog(LogLevel::Info, "Verifying checksum");
				verified = m_transport->VerifyFirmwareChecksum(static_cast<uint32_t>(firmware.size()), crc16);
			} while (!verified && ++numRetries < 3);

			if (!verified)
			{
				finish(RequestResult::Failed,
					   "Could not update firmware after 3 attempts. Please install it manually.");
				m_transport->ResetConnection();
				return;
			}

			// Wait for the IAP binary to restart the controller
			m_transport->WaitForIapReset();
			PostLog(LogLevel::Info, "Firmware update successful");
			finish(RequestResult::Success, {});
		}
		catch (const std::exception& e)
		{
			const std::string message = std::string("Failed to update firmware: ") + e.what();
			finish(RequestResult::Failed, message);
			// Force a clean handshake; the controller state is unknown after a failed flash
			m_transport->ResetConnection();
		}
	}

} // namespace Duet::Sbc
