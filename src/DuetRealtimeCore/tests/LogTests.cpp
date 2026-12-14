// The log output of the library (Platform/Log.h): fragments gathered into whole lines per thread at
// the most severe level of any fragment, and those lines reaching DuetControlServer as Log events once
// a LinkService exists, without debug lines crowding out the events that matter.

#include "TestSupport.h"

#include <Config/Configuration.h>
#include <Interface/LinkEvents.h>
#include <Interface/LinkService.h>
#include <Interface/Socket/SocketTransport.h>
#include <Platform/Log.h>
#include <Platform/RingBuffer.h>

#include <unistd.h>

#include <cstring>
#include <memory>
#include <string>
#include <thread>
#include <vector>

using namespace Duet::Sbc;

namespace
{
	class CapturingSink final : public LogSink
	{
	  public:
		std::vector<std::string> lines;
		std::vector<LogLevel> levels;

		void WriteLine(LogLevel level, std::string_view line) noexcept override
		{
			lines.emplace_back(line);
			levels.push_back(level);
		}
	};

	// DDA::DebugPrint writes one line as a dozen calls, none of which ends it until the last
	void FragmentsBecomeOneLine()
	{
		CapturingSink sink;
		(void)InstallLogSink(&sink);

		DebugPrintf("pr %u ts=%u", 3U, 1000U);
		DebugPrintf(" vec=");
		CHECK(sink.lines.empty(), "nothing is handed over before the line ends");
		DebugPrintf("[1 0]\n");

		RemoveLogSink(&sink);
		CHECK(sink.lines.size() == 1, "the fragments are handed over as one line");
		CHECK(!sink.lines.empty() && sink.lines[0] == "pr 3 ts=1000 vec=[1 0]", "without its newline");
	}

	void OneFragmentCanHoldSeveralLines()
	{
		CapturingSink sink;
		(void)InstallLogSink(&sink);

		DebugPrintf("first\nsecond\nthird");
		CHECK(sink.lines.size() == 2, "each newline ends a line");
		DebugPrintf("\n");

		RemoveLogSink(&sink);
		CHECK(sink.lines.size() == 3, "and the rest waits for its own newline");
		CHECK(sink.lines.size() == 3 && sink.lines[2] == "third", "in order");
	}

	// A line longer than the buffer is handed over in pieces rather than truncated
	void AnOverlongLineArrivesInPieces()
	{
		CapturingSink sink;
		(void)InstallLogSink(&sink);

		const std::string chunk(100, 'x');
		for (int i = 0; i < 10; ++i)
		{
			DebugPrintf("%s", chunk.c_str());
		}
		DebugPrintf("\n");

		RemoveLogSink(&sink);
		size_t total = 0;
		for (const std::string& line : sink.lines)
		{
			total += line.size();
		}
		CHECK(sink.lines.size() > 1, "the line is split");
		CHECK(total == 1000, "none of it is lost");
	}

	// The motion thread and a managed thread calling the C API can be part-way through lines at once
	void EachThreadHasItsOwnLine()
	{
		CapturingSink sink;
		(void)InstallLogSink(&sink);

		DebugPrintf("main ");
		std::thread other([] { DebugPrintf("other line\n"); });
		other.join();
		DebugPrintf("line\n");

		RemoveLogSink(&sink);
		CHECK(sink.lines.size() == 2, "two lines");
		CHECK(sink.lines.size() == 2 && sink.lines[0] == "other line" && sink.lines[1] == "main line",
			  "neither thread's text is mixed into the other's line");
	}

	void RemovingAnotherSinkLeavesTheInstalledOne()
	{
		CapturingSink installed;
		CapturingSink other;
		CHECK(InstallLogSink(&installed), "a sink installs when there is none");
		CHECK(!InstallLogSink(&other), "a second sink does not replace the first");
		RemoveLogSink(&other);

		DebugPrintf("still here\n");

		RemoveLogSink(&installed);
		CHECK(installed.lines.size() == 1, "a sink that is not installed cannot take the installed one away");
		CHECK(other.lines.empty(), "and receives nothing");
	}

	// Debug output is Information; the problems the library reports whatever M111 says are not
	void EachLineCarriesItsLevel()
	{
		CapturingSink sink;
		(void)InstallLogSink(&sink);

		DebugPrintf("debug\n");
		LogMessage("message\n");
		LogWarning("warning\n");
		LogError("error\n");
		DebugPrintf("move 3 ");
		LogError("dropped\n");
		DebugPrintf("after\n");

		RemoveLogSink(&sink);
		const std::vector<LogLevel> expected = {LogLevel::Info, LogLevel::Info, LogLevel::Warning, LogLevel::Error,
												LogLevel::Error, LogLevel::Info};
		CHECK(sink.levels == expected, "each line at its level");
		CHECK(sink.lines.size() == 6 && sink.lines[4] == "move 3 dropped",
			  "a line is at the most severe level of any of its parts");
	}

	// A thread a handle owns sends its lines to that handle, not to the process sink
	void AThreadSinkTakesPrecedence()
	{
		CapturingSink process;
		CapturingSink owner;
		(void)InstallLogSink(&process);

		std::thread motion(
			[&owner]
			{
				const ThreadLogSink logTo(owner);
				DebugPrintf("from the motion thread\n");
			});
		motion.join();
		DebugPrintf("from elsewhere\n");

		RemoveLogSink(&process);
		CHECK(owner.lines.size() == 1 && owner.lines[0] == "from the motion thread", "the owned thread's line goes to its sink");
		CHECK(process.lines.size() == 1 && process.lines[0] == "from elsewhere", "other threads use the process sink");
	}

	std::unique_ptr<LinkService> CreateUnconnected()
	{
		Config config;
		config.transport = TransportKind::Socket;
		config.socketPath = "/tmp/duet-log-test-" + std::to_string(::getpid()) + ".sock";
		return std::make_unique<LinkService>(config, std::make_unique<SocketTransport>(config));
	}

	// What a link's inbound ring holds, drained
	struct Drained
	{
		std::vector<std::string> logged;
		std::vector<uint8_t> levels;
		size_t moveCompleted = 0;
	};

	Drained Drain(LinkService& link)
	{
		RingBuffer& inbound = link.Inbound();
		Drained drained;
		while (const std::optional<ByteSpan> record = inbound.Peek())
		{
			InboundEventHeader header{};
			if (record->size() >= sizeof(header))
			{
				std::memcpy(&header, record->data(), sizeof(header));
			}
			if (header.type == static_cast<uint16_t>(InboundEventType::Log) && record->size() >= sizeof(LogEvent))
			{
				LogEvent event{};
				std::memcpy(&event, record->data(), sizeof(event));
				drained.levels.push_back(event.level);
				drained.logged.emplace_back(reinterpret_cast<const char*>(record->data()) + sizeof(LogEvent),
											record->size() - sizeof(LogEvent));
			}
			else if (header.type == static_cast<uint16_t>(InboundEventType::MoveCompleted))
			{
				++drained.moveCompleted;
			}
			(void)inbound.Consume();
		}
		return drained;
	}

	// What DuetControlServer logs at Information, which is where M111 output has to be seen
	void ALinkPostsEachLineAsAnInformationLogEvent()
	{
		const std::unique_ptr<LinkService> link = CreateUnconnected();
		DebugPrintf("pr 0 ts=0");
		DebugPrintf(" DDA: s=1\n");
		LogWarning("could not mlock\n");

		const Drained drained = Drain(*link);
		CHECK(drained.logged.size() == 2, "one Log event for each line");
		CHECK(drained.logged.size() == 2 && drained.logged[0] == "pr 0 ts=0 DDA: s=1", "carrying the whole line");
		CHECK(drained.levels.size() == 2 && drained.levels[0] == static_cast<uint8_t>(LogLevel::Info), "debug output at Information");
		CHECK(drained.levels.size() == 2 && drained.levels[1] == static_cast<uint8_t>(LogLevel::Warning), "a warning at Warning");
	}

	// M111 output that outruns the dispatcher is dropped before it can push out the events that matter,
	// and the gap is reported once there is room again
	void DebugLinesGiveWayToOtherEvents()
	{
		const std::unique_ptr<LinkService> link = CreateUnconnected();
		const std::string line(200, 'p');
		for (int i = 0; i < 2000; ++i)
		{
			DebugPrintf("%s\n", line.c_str());
		}
		LogWarning("still reported\n");

		MoveCompletedEvent completed{};
		completed.header.type = static_cast<uint16_t>(InboundEventType::MoveCompleted);
		for (int i = 0; i < 100; ++i)
		{
			link->PostEventFromOtherThread(InboundEventType::MoveCompleted, AsBytes(completed));
		}

		const Drained flooded = Drain(*link);
		CHECK(flooded.logged.size() < 2000, "debug lines stop short of filling the ring");
		CHECK(flooded.moveCompleted == 100, "every motion event still fits");
		CHECK(!flooded.logged.empty() && flooded.logged.back() == "still reported", "and so does a warning");

		DebugPrintf("after the backlog\n");
		const Drained after = Drain(*link);
		CHECK(after.logged.size() == 2, "the next debug line is preceded by a report of the gap");
		CHECK(after.logged.size() == 2 && after.logged[0].find("debug line(s) dropped") != std::string::npos
				  && after.levels[0] == static_cast<uint8_t>(LogLevel::Warning),
			  "at Warning");
		CHECK(after.logged.size() == 2 && after.logged[1] == "after the backlog", "followed by the line");
	}

	// A second link leaves the process sink with the first, while its own threads still reach it
	void ASecondLinkKeepsItsThreadsOutput()
	{
		const std::unique_ptr<LinkService> first = CreateUnconnected();
		const std::unique_ptr<LinkService> second = CreateUnconnected();

		std::thread motion(
			[&second]
			{
				const ThreadLogSink logTo(second->DebugLog());
				DebugPrintf("second's motion thread\n");
			});
		motion.join();
		DebugPrintf("a managed thread\n");

		const Drained toFirst = Drain(*first);
		const Drained toSecond = Drain(*second);
		CHECK(toFirst.logged.size() == 1 && toFirst.logged[0] == "a managed thread", "the first link is the process sink");
		CHECK(toSecond.logged.size() == 1 && toSecond.logged[0] == "second's motion thread",
			  "the second link receives its own thread's lines");
	}

	void AGoneLinkIsNoLongerTheSink()
	{
		{
			const std::unique_ptr<LinkService> link = CreateUnconnected();
		}

		// Goes to stderr rather than through the destroyed link
		DebugPrintf("after the link\n");

		CapturingSink sink;
		(void)InstallLogSink(&sink);
		DebugPrintf("to the new sink\n");
		RemoveLogSink(&sink);
		CHECK(sink.lines.size() == 1, "a sink installed afterwards receives the output");
	}
	// A fragment cut short at the fragment buffer's length may have lost its newline, so it ends its
	// line rather than running on into the next
	void ATruncatedFragmentEndsItsLine()
	{
		CapturingSink sink;
		{
			const ThreadLogSink logTo(sink);
			const std::string overlong(300, 'x');
			DebugPrintf("%s\n", overlong.c_str());
			DebugPrintf("next\n");
		}

		CHECK(sink.lines.size() == 2, "two lines");
		CHECK(sink.lines.size() == 2 && sink.lines[1] == "next", "the next line stands alone");
		CHECK(!sink.lines.empty() && sink.lines[0].size() < 300 && sink.lines[0].find_first_not_of('x') == std::string::npos,
			  "the long line is cut short");
	}
} // namespace

int main()
{
	std::printf("Debug log:\n");
	FragmentsBecomeOneLine();
	OneFragmentCanHoldSeveralLines();
	AnOverlongLineArrivesInPieces();
	EachThreadHasItsOwnLine();
	RemovingAnotherSinkLeavesTheInstalledOne();
	EachLineCarriesItsLevel();
	AThreadSinkTakesPrecedence();
	ALinkPostsEachLineAsAnInformationLogEvent();
	DebugLinesGiveWayToOtherEvents();
	ASecondLinkKeepsItsThreadsOutput();
	AGoneLinkIsNoLongerTheSink();
	ATruncatedFragmentEndsItsLine();
	return TestSupport::Summarise("debug log");
}
