/*
 * Log.h
 *
 * Where debugPrintf() output from the imported motion code goes.
 *
 * The motion thread runs SCHED_FIFO, so it must not write to a file descriptor: a pipe nobody is
 * draining blocks, and blocking that thread is the failure this component exists to prevent. So the
 * output goes to a sink. A thread a handle owns sends its lines to that handle's LinkService through
 * ThreadLogSink; any other thread uses the process sink, which the first LinkService installs. The
 * LinkService posts each line to its inbound event ring, where DuetControlServer's dispatcher drains
 * it into its own log.
 *
 * The motion sources write one line as several calls, so the text is gathered per thread and the
 * sink is handed whole lines, at the most severe level any part of the line was written at. With no
 * sink the lines go to stderr, which is what the unit tests and the offline harness want.
 */

#ifndef SRC_PLATFORM_LOG_H_
#define SRC_PLATFORM_LOG_H_

#include <Config/MachineLimits.h>
#include <Interface/LinkEvents.h>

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

// Debug output from the motion sources, at Information. Routed to the sink below rather than to
// stdout: the motion thread runs SCHED_FIFO, and a write() to a pipe nobody is draining would block it.
void DebugPrintf(const char* fmt, ...) noexcept __attribute__((format(printf, 1, 2)));

namespace Duet::Sbc
{
	// Receives the debug output one whole line at a time, without its newline
	class LogSink
	{
	  public:
		// Called on whichever thread wrote the line, including the motion thread, so it must not block
		virtual void WriteLine(LogLevel level, std::string_view line) noexcept = 0;

	  protected:
		LogSink() = default;
		~LogSink() = default;
		LogSink(const LogSink&) = default;
		LogSink& operator=(const LogSink&) = default;
		LogSink(LogSink&&) = default;
		LogSink& operator=(LogSink&&) = default;
	};

	// Make `sink` the process sink, which receives the lines of every thread without a ThreadLogSink.
	// False, and nothing changes, if another sink is installed already.
	bool InstallLogSink(LogSink* sink) noexcept;

	// Stop sending lines to `sink`, if it is the process sink; the lines go to stderr again
	void RemoveLogSink(LogSink* sink) noexcept;

	// Sends the calling thread's lines to `sink` for as long as it exists, in place of the process
	// sink. For the threads a handle owns, so that their lines reach that handle's link whatever other
	// handles the process has. The sink must outlive this.
	class ThreadLogSink
	{
	  public:
		explicit ThreadLogSink(LogSink& sink) noexcept;
		~ThreadLogSink();

		ThreadLogSink(const ThreadLogSink&) = delete;
		ThreadLogSink& operator=(const ThreadLogSink&) = delete;
		ThreadLogSink(ThreadLogSink&&) = delete;
		ThreadLogSink& operator=(ThreadLogSink&&) = delete;

	  private:
		LogSink* m_previous;
	};

	// Format text and add it to the calling thread's line, handing the line to the sink at each
	// newline. This stands in for the firmware's Platform::MessageF, at Information.
	void LogMessage(const char* fmt, ...) noexcept __attribute__((format(printf, 1, 2)));

	// As LogMessage, for a problem that has to be reported whatever M111 has turned on
	void LogWarning(const char* fmt, ...) noexcept __attribute__((format(printf, 1, 2)));
	void LogError(const char* fmt, ...) noexcept __attribute__((format(printf, 1, 2)));
} // namespace Duet::Sbc

#endif /* SRC_PLATFORM_LOG_H_ */
