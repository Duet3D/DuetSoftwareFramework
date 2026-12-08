// C ABI wrapping the SBC interface so it can be consumed from C# via P/Invoke (or any other
// language). Kept intentionally small and free of C++ types on the boundary. Built into
// libduet_realtime_core.so.
//
// The design point is that the caller's threads and the SPI interface thread never block each other:
// work is exchanged through lock-free ring buffers, so the interface thread can hold SCHED_FIFO on an
// isolated core while the caller runs a garbage-collected runtime. Incoming events are drained with
// the zero-copy Peek/Consume pair; outgoing work is pushed with the Queue*/Request* calls.
//
// The record layouts carried by the rings are defined in LinkEvents.h and mirrored in C# by
// DuetControlServer/Link/Native/LinkEvents.cs.
//
// Threading:
//   - Queue*/Request*/RequestTransfer are safe to call from any thread, concurrently.
//   - PeekEvent/ConsumeEvent/WaitForEvent form a SINGLE-consumer API: exactly one thread may use them.
//   - Create/Connect/Start/Stop/Destroy are expected to be called from one owning thread.
#pragma once

#include <stdint.h>

#ifdef __cplusplus
extern "C"
{
#endif

	using DuetRTHandle = struct DuetRTHandle;

	// Configuration passed across the ABI. Mirrors duet::sbc::Config. Any string may be null to use the
	// built-in default.
	using DuetRTConfig = struct
	{
		const char* spiDevice;
		uint32_t spiFrequency;
		int32_t spiTransferMode;
		int32_t bufferSize;

		const char* gpioChipDevice;
		int32_t transferReadyPin;
		int32_t dataAvailablePin;
		int32_t sbcDataAvailablePin; // < 0 disables the scope-trigger output line

		int32_t isolateInterfaceThread; // bool
		int32_t isolatedCoreId;
		int32_t useRealtimeScheduling; // bool
		int32_t interfaceRtPriority;

		int32_t sbcConnectTimeout;
		int32_t sbcTransferTimeout;
		int32_t sbcConnectionTimeout;
		int32_t sbcConnectionKeepAliveInterval;
		int32_t maxSbcRetries;

		int32_t updateOnly; // bool: tolerate a newer-than-supported protocol version so it can be flashed

		// Which transport carries the link: 0 = SPI (the real controller over spidev), 1 = socket
		// (the same transfer protocol over a Unix domain socket to a virtual controller; see
		// DuetSpiProtocol/SocketLinkFormats.h). Mirrors duet::sbc::TransportKind.
		int32_t transport;
		// Socket transport only: path of the Unix domain socket the virtual controller listens on
		const char* socketPath;

		// SPI transport only: what carries the bus and lines, 0 = Linux (spidev and the GPIO character
		// device), 1 = emulator (the emulator link; see Hardware/Emulator/EmulatorLinkFormats.h). Mirrors
		// Duet::Sbc::SpiHardwareKind.
		int32_t spiHardware;
		// Emulator hardware only: path of the Unix domain socket the emulated controller listens on
		const char* emulatorSocketPath;
	};

	// Fill `config` with the default values.
	void DuetRT_DefaultConfig(DuetRTConfig* config);

	// Create an interface instance. Returns null on failure and writes an error message into
	// errorBuf (if non-null). The instance must be freed with DuetRT_Destroy.
	DuetRTHandle* DuetRT_Create(const DuetRTConfig* config, char* errorBuf, int32_t errorBufLen);

	// Connect to the firmware (blocking). Returns 0 on success, non-zero on failure (message in errorBuf).
	int32_t DuetRT_Connect(DuetRTHandle* h, char* errorBuf, int32_t errorBufLen);

	// Start / stop the transfer loop.
	void DuetRT_Start(DuetRTHandle* h);
	void DuetRT_Stop(DuetRTHandle* h);

	// --- Outbound: queue work for the transfer loop (any thread) ---

	// These return 0 on success and non-zero if the outbound ring is full (i.e. the message was NOT
	// queued and the caller must surface that rather than lose it).
	// The Queue* calls return the sequence number the command was given, or -1 if it was refused
	int64_t DuetRT_QueueMessage(DuetRTHandle* h, uint32_t flags, const char* message, int32_t length);
	int64_t DuetRT_QueueCanMessage(DuetRTHandle* h,
								   uint16_t txToken,
								   uint16_t msgType,
								   uint16_t replyType,
								   uint8_t dstAddress,
								   int32_t isResponse,
								   const uint8_t* payload,
								   int32_t length);
	// requestId may be 0 for fire-and-forget; otherwise the outcome arrives as a RequestCompleted event.
	int64_t DuetRT_QueueEnableCan(DuetRTHandle* h, int32_t enable, uint32_t requestId);
	void DuetRT_RequestEmergencyStop(DuetRTHandle* h, uint32_t requestId);
	void DuetRT_RequestReset(DuetRTHandle* h, uint32_t requestId);

	// Stage a firmware update. `iap` and `firmware` must remain valid and pinned until the matching
	// RequestCompleted event arrives. Returns 0 on success, non-zero if an update is already running.
	int32_t DuetRT_RequestFirmwareUpdate(DuetRTHandle* h,
										 const uint8_t* iap,
										 int32_t iapLength,
										 const uint8_t* firmware,
										 int32_t firmwareLength,
										 uint16_t firmwareCrc16,
										 uint32_t requestId);

	// Ask for a transfer without new data (e.g. to flush a queued request promptly).
	void DuetRT_RequestTransfer(DuetRTHandle* h);

	// --- Inbound: drain events (single consumer thread only) ---

	// Point `data`/`length` at the next event record without copying it. Returns 1 if an event is
	// available, 0 otherwise. The pointer stays valid until the next DuetRT_ConsumeEvent call.
	int32_t DuetRT_PeekEvent(DuetRTHandle* h, const uint8_t** data, int32_t* length);

	// Release the event most recently returned by DuetRT_PeekEvent.
	void DuetRT_ConsumeEvent(DuetRTHandle* h);

	// Block until an event is available, the timeout elapses, or the loop is stopped.
	// Returns 1 if an event is (probably) available, 0 on timeout.
	int32_t DuetRT_WaitForEvent(DuetRTHandle* h, int32_t timeoutMs);

	// --- Diagnostics ---
	int32_t DuetRT_GetProtocolVersion(DuetRTHandle* h);
	double DuetRT_GetMaxPinWaitMs(DuetRTHandle* h);
	double DuetRT_GetMaxFullTransferDelayMs(DuetRTHandle* h);
	int32_t DuetRT_GetTfrPinGlitches(DuetRTHandle* h);
	int32_t DuetRT_GetMissedEdges(DuetRTHandle* h);
	int32_t DuetRT_GetResyncCount(DuetRTHandle* h);
	// Events dropped because the inbound ring was full (i.e. the consumer could not keep up).
	uint64_t DuetRT_GetDroppedEvents(DuetRTHandle* h);

	// --- Motion ---
	//
	// The motion engine runs on its own thread inside the library. These calls hand moves to it and
	// read back what it has done; none of them blocks on that thread, because the caller is a
	// garbage-collected runtime and the motion thread must not wait on one.

	// Machine description, pushed down from DuetControlServer. Mirrors Motion::MachineConfig; the
	// managed side builds the bytes and this copies them, so the struct is not repeated here.
	// Safe only while no move is in flight.
	int32_t DuetRT_MotionConfigure(DuetRTHandle* h, const void* config, int32_t length);

	// Start and stop the motion thread. `rtPriority` is a SCHED_FIFO priority, or 0 for the default
	// scheduler; it must be below the interface thread's, so that a late transfer never waits on a
	// move being prepared.
	int32_t DuetRT_MotionStart(DuetRTHandle* h, int32_t rtPriority);
	void DuetRT_MotionStop(DuetRTHandle* h);

	// 1 if the ring has room for another move. Advisory: it may have room again a moment later. 0
	// until DuetRT_MotionStart has built the rings.
	int32_t DuetRT_MotionCanAddMove(DuetRTHandle* h, int32_t ring);

	// Queue a move. `moveParams` is a MoveParamsHeader followed by its two arrays; see
	// Motion/MoveParams.h and its C# mirror. Returns 1 if queued, 0 if the caller must retry.
	int32_t DuetRT_MotionSubmitMove(DuetRTHandle* h, const void* moveParams, int32_t length);

	// Ask the ring to stop early and drop the moves after it. Returns 1 if the request was queued,
	// 0 if the queue was full and it was not.
	//
	// The answer does not come back from this call. Dropping a move frees its segments, which only
	// the motion thread may do, so the request is queued and DuetRT_MotionGetFeedholdResult reports
	// what happened once it has acted. Read the sequence first and wait for it to change.
	// `kind` is 0 for RepRapFirmware's search for a junction that is already slow enough to stop at,
	// and 1 for the feedhold that plans a deceleration of its own.
	int32_t DuetRT_MotionRequestStop(DuetRTHandle* h, int32_t kind);

	// What the last feedhold did. `sequence` counts completed feedholds, `stopped` is 1 if the ring
	// was brought to a planned stop and 0 if there was nothing it could stop before, in which case
	// the caller waits for the ring to drain as it did before. Returns 1 on success.
	//
	// `restEndpointsOut` receives where the machine will come to rest in microsteps, which is what
	// the planner resynchronises against after a stop - the moves the stop could not recall carry
	// the machine on past wherever DuetRT_MotionGetMotorPositions reads at the time. Only
	// meaningful when `stopped` is 1. Pass a null pointer and a count of 0 to skip it.
	int32_t DuetRT_MotionGetFeedholdResult(DuetRTHandle* h,
										   uint32_t* sequenceOut,
										   uint32_t* firstPurgedMoveIdOut,
										   uint32_t* movesPurgedOut,
										   uint32_t* lastSurvivingMoveIdOut,
										   int32_t* stoppedOut,
										   int32_t* restEndpointsOut,
										   int32_t restEndpointCount);

	// Motor positions in microsteps and the step-clock time they were taken at. Returns how many
	// were written. Reads a snapshot rather than the live state, so it never stalls the motion
	// thread and never tears.
	int32_t DuetRT_MotionGetMotorPositions(DuetRTHandle* h, int32_t* stepsOut, int32_t count, uint32_t* whenTicks);

	// Where the drives are now, interpolated within the segment each is running. GetMotorPositions
	// reports the commanded position instead, which is what the planner resynchronises against.
	int32_t DuetRT_MotionGetLivePositions(DuetRTHandle* h, int32_t* stepsOut, int32_t count, uint32_t* whenTicks);

	// Where one drive was at a given step-clock time during move `moveId`, a move that checks
	// endstops, or during the latest such move if `moveId` is 0: the steps its boards had taken since
	// the move started, and its endpoint in microsteps. This is what undoing an endstop overshoot
	// needs: the position at the instant the switch fired rather than the one the stop message
	// caught. Only this side can answer it, because only this side planned the move.
	//
	// `usedTimestamp` reports whether the answer came from evaluating at `whenTicks` or from where the
	// drive is now. It is 0 when `whenTicks` is 0 - what a board using the older message reports - and
	// when the step-clock fit is not yet trusted. Falling back leaves the travel between the trigger and
	// the report uncorrected, which the caller has to be able to tell.
	//
	// Returns 1 on success, 0 if no such move is kept or it does not move `drive`.
	int32_t DuetRT_MotionGetPositionAt(DuetRTHandle* h,
									   uint32_t moveId,
									   int32_t drive,
									   uint32_t whenTicks,
									   int32_t* stepsTakenOut,
									   int32_t* endpointOut,
									   int32_t* usedTimestampOut);

	// Force motor positions, after homing or a move that stopped early. The endpoint each ring
	// measures its next move from follows, because a move is scheduled as the difference between two
	// endpoints - so a position the rings never heard about would be undone by the next move.
	//
	// Queued for the motion thread, which takes it up before any move submitted after this call.
	// Returns 1 if it was taken, 0 if the queue was full and the caller must retry - a dropped
	// position is a machine that thinks it is somewhere it is not.
	int32_t DuetRT_MotionSetMotorPositions(DuetRTHandle* h,
										   uint32_t driveMask,
										   const int32_t* positions,
										   int32_t count);

	// State DCS decides from its own bookkeeping each cycle, stored for the motion thread to read.
	void DuetRT_MotionSetRingState(DuetRTHandle* h, int32_t ring, int32_t shouldStartMove, int32_t waitingForEmpty);

	uint32_t DuetRT_MotionGetScheduledMoves(DuetRTHandle* h, int32_t ring);
	uint32_t DuetRT_MotionGetCompletedMoves(DuetRTHandle* h, int32_t ring);
	// Submissions refused because the queue was full. Non-zero means DCS ignored a retry.
	uint32_t DuetRT_MotionGetSubmissionsDropped(DuetRTHandle* h);

	// 1 while a submitted move has not yet been taken up by the motion thread. A ring's scheduled
	// count only rises once it has, so asking the rings alone whether the machine has stopped is
	// answered "yes" about a move that has not started. Anything waiting for standstill must check
	// both.
	int32_t DuetRT_MotionHasPendingSubmissions(DuetRTHandle* h);

	// Forced positions the motion thread has adopted. Compared against what the caller believes it
	// has sent, this is the difference between a position that was queued and one that took effect.
	uint32_t DuetRT_MotionGetForcedPositionsApplied(DuetRTHandle* h);

	// Everything M122 reports about the motion engine. Counters rather than text: the caller owns
	// the wording of the report, as it does for the step clock stats below.
	using DuetRTRingStats = struct
	{
		uint32_t scheduledMoves;
		uint32_t completedMoves;
		uint32_t numLookaheadErrors;
		uint32_t numLookaheadUnderruns;
		uint32_t numNoMoveUnderruns;
	};

	// Movement systems the engine builds. Must match Motion::maxRings.
#define DUET_REALTIME_CORE_MAX_RINGS 2

	using DuetRTMotionStats = struct
	{
		uint32_t segmentsCreated;		 // MoveSegments allocated since startup
		uint32_t movementDelayTicks;	 // how far the movement timebase lags the raw step clock
		uint32_t submissionsDropped;	 // moves refused because the submission queue was full
		uint32_t forcedPositionsApplied; // positions the motion thread has adopted
		uint32_t droppedSchedulePackets; // ScheduleMove packets the link refused: motion was lost
		DuetRTRingStats rings[DUET_REALTIME_CORE_MAX_RINGS];
	};

	void DuetRT_MotionGetStats(DuetRTHandle* h, DuetRTMotionStats* stats);

	// Zero the error and underrun counters. Separate from reading them, so that reporting twice does
	// not show zeros the second time.
	void DuetRT_MotionResetStats(DuetRTHandle* h);

	// --- Step clock ---
	//
	// The SBC has no step clock of its own: it models the controller's, from the MasterClock packet
	// the controller sends every transfer. Move start times are in that timebase, so how well the
	// model tracks is how well moves land - a move scheduled against a model that is out by more
	// than the preparation margin arrives late.

	// The current step-clock reading, in the controller's ticks.
	uint32_t DuetRT_GetStepClockTicks(DuetRTHandle* h);

	// How far the movement timebase lags the raw step clock, in ticks. Moves are scheduled in the
	// movement timebase and an endstop's trigger timestamp is a reading of the raw one, so this is
	// the difference between the two clocks the endstop correction has to reconcile. It only grows,
	// and it grows whenever any board reports that it could not keep up.
	uint32_t DuetRT_GetMovementDelay(DuetRTHandle* h);

	// How the model is tracking. Mirrors StepTimer::ClockStats; see LinkEvents.cs's counterpart for
	// the managed shape. `synced` is 0 until the fit has enough samples to be trusted, during which
	// the model still works but is anchored to the last sample at the nominal rate.
	using DuetRTClockStats = struct
	{
		double driftPpm;			 // fitted rate minus nominal, in parts per million
		uint32_t numSamples;		 // samples in the current fit
		uint32_t peakResidualNs;	 // largest deviation of a sample from the fit since startup
		uint32_t numBackwardClamps;	 // times a new fit would have made the reading go backwards
		uint32_t numRejectedSamples; // samples discarded as implausible
		int32_t synced;
	};

	void DuetRT_GetClockStats(DuetRTHandle* h, DuetRTClockStats* stats);

	// --- Test seam ---
	//
	// Pin the SBC's local time base (Platform/LocalClock.h) to a caller-controlled value instead of
	// CLOCK_MONOTONIC, or move it if it is pinned already. Everything native that is timed reads it:
	// the step-clock model, the transfer timeouts and the keep-alive, so nothing native falls due
	// until the caller moves it, and moving it wakes every native wait to look at its deadline again.
	// Process-wide, like the clock it replaces. Never call this against a real controller: the model
	// would fit real ticks against a clock that does not move.
	void DuetRT_PinLocalClock(int64_t ns);
	// Restore CLOCK_MONOTONIC as the local time base.
	void DuetRT_UnpinLocalClock(void);

	// Start counting the native threads' activity (Platform/Activity.h), for a bench that drives the
	// clock itself. Call it once, before DuetRT_Create; until then the calls below report nothing.
	void DuetRT_EnableActivityTracking(void);

	// How much the native threads have left to do (Platform/Activity.h): threads running plus
	// wake-ups and inbound events not yet taken. 0 means every native thread is waiting for the clock
	// or for something from outside, which is when a bench driving the clock may move it again.
	int64_t DuetRT_GetPendingActivity(void);

	// What the pending activity is made of, as text for a bench that has waited too long for it:
	// inbound events and wake-ups not yet taken, and each thread that takes part, running or waiting.
	// Writes at most `capacity` bytes including the terminating NUL; returns the length it needed.
	int32_t DuetRT_DescribeActivity(char* buffer, int32_t capacity);

	// Thread-pool threads parked in a native wait, which a bench watching the thread pool counts as
	// waiting rather than working
	int64_t DuetRT_GetParkedElsewhere(void);

	// For DuetControlServer's own dedicated threads to take part in the pending activity: a thread
	// that has started counts as running except while it waits in the library. Per calling thread.
	void DuetRT_ActivityThreadStarted(void);
	void DuetRT_ActivityThreadStopped(void);

	// The emulator link in lockstep (Hardware/Emulator/EmulatorLinkFormats.h). Each returns 0 when no
	// emulator link is connected.
	//   GetCounts: exchanges sent to the emulator and frames received from it so far.
	//   NextFrameTime: the emulated time of the oldest frame held; 0 if none is held.
	//   ReleaseFrame: deliver the oldest frame held; 0 if none is held.
	int32_t DuetRT_EmulatorGetCounts(uint32_t* framesSent, uint32_t* framesReceived);
	int32_t DuetRT_EmulatorNextFrameTime(int64_t* ns);
	int32_t DuetRT_EmulatorReleaseFrame(void);

	// Destroy the instance (stops the loop first).
	void DuetRT_Destroy(DuetRTHandle* h);

#ifdef __cplusplus
}
#endif
