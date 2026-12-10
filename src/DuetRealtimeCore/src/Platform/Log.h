/*
 * Log.h
 *
 * Where debugPrintf() output from the imported motion code goes.
 *
 * The motion thread runs SCHED_FIFO, so it must not write to a file descriptor: a pipe nobody is
 * draining blocks, and blocking that thread is the failure this component exists to prevent. So the
 * output goes to a sink that the owner installs. LinkService installs itself, and posts each line to
 * its inbound event ring, where DuetControlServer's dispatcher drains it into its own log.
 *
 * The motion sources write one line as several DebugPrintf calls, so the text is gathered per thread
 * and the sink is handed whole lines. With no sink installed the lines go to stderr, which is what
 * the unit tests and the offline harness want.
 */

#ifndef SRC_PLATFORM_LOG_H_
#define SRC_PLATFORM_LOG_H_

#include <Config/MachineLimits.h>

#include <string_view>

// Debug topics, as M111 P selects them. Numbered as RepRapFirmware's Module enum (RepRapFirmware.h),
// which DuetControlServer's DebugModule follows too, so the number M111 names crosses the C ABI as is
enum class Module : uint8_t
{
	Platform = 0,
	Network,
	Webserver,
	Gcodes,
	Move,
	Heat,
	Kinematics,
	InputShaping,
	Debug,
	PrintMonitor,
	Storage,
	PortControl,
	DuetExpansion,
	FilamentSensors,
	WiFi,
	Display,
	SbcInterface,
	CAN,
	Expansion,
	NumModules
};

// Debug output from the motion sources. Routed to the sink below rather than to stdout: the motion
// thread runs SCHED_FIFO, and a write() to a pipe nobody is draining would block it.
void DebugPrintf(const char* fmt, ...) noexcept __attribute__((format(printf, 1, 2)));

namespace Duet::Sbc
{
	// Receives the debug output one whole line at a time, without its newline
	class LogSink
	{
	  public:
		// Called on whichever thread wrote the line, including the motion thread, so it must not block
		virtual void WriteLine(std::string_view line) noexcept = 0;

	  protected:
		LogSink() = default;
		~LogSink() = default;
		LogSink(const LogSink&) = default;
		LogSink& operator=(const LogSink&) = default;
		LogSink(LogSink&&) = default;
		LogSink& operator=(LogSink&&) = default;
	};

	// Send every line to `sink` from now on, in place of whichever sink was installed before
	void SetLogSink(LogSink* sink) noexcept;

	// Stop sending lines to `sink`, if it is still the one installed; the lines go to stderr again
	void RemoveLogSink(LogSink* sink) noexcept;

	// Format text and add it to the calling thread's line, handing the line to the sink at each
	// newline. This is what the motion sources reach through DebugPrintf, and what stands in for the
	// firmware's Platform::MessageF.
	void LogMessage(const char* fmt, ...) noexcept __attribute__((format(printf, 1, 2)));
} // namespace Duet::Sbc

#endif /* SRC_PLATFORM_LOG_H_ */
