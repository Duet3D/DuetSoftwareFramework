// The debug output of the motion sources (Platform/Log.h): DebugPrintf fragments gathered into whole
// lines per thread, and those lines reaching DuetControlServer as Information Log events once a
// LinkService exists.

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

		void WriteLine(std::string_view line) noexcept override { lines.emplace_back(line); }
	};

	// DDA::DebugPrint writes one line as a dozen calls, none of which ends it until the last
	void FragmentsBecomeOneLine()
	{
		CapturingSink sink;
		SetLogSink(&sink);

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
		SetLogSink(&sink);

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
		SetLogSink(&sink);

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
		SetLogSink(&sink);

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
		SetLogSink(&installed);
		RemoveLogSink(&other);

		DebugPrintf("still here\n");

		RemoveLogSink(&installed);
		CHECK(installed.lines.size() == 1, "a sink that was replaced cannot take the new one away");
	}

	std::unique_ptr<LinkService> CreateUnconnected()
	{
		Config config;
		config.transport = TransportKind::Socket;
		config.socketPath = "/tmp/duet-log-test-" + std::to_string(::getpid()) + ".sock";
		return std::make_unique<LinkService>(config, std::make_unique<SocketTransport>(config));
	}

	// What DuetControlServer logs at Information, which is where M111 output has to be seen
	void ALinkPostsEachLineAsAnInformationLogEvent()
	{
		const std::unique_ptr<LinkService> link = CreateUnconnected();
		DebugPrintf("pr 0 ts=0");
		DebugPrintf(" DDA: s=1\n");

		RingBuffer& inbound = link->Inbound();
		std::vector<std::string> logged;
		std::vector<uint8_t> levels;
		while (const std::optional<ByteSpan> record = inbound.Peek())
		{
			if (record->size() >= sizeof(LogEvent))
			{
				LogEvent event{};
				std::memcpy(&event, record->data(), sizeof(event));
				if (event.header.type == static_cast<uint16_t>(InboundEventType::Log))
				{
					levels.push_back(event.level);
					logged.emplace_back(reinterpret_cast<const char*>(record->data()) + sizeof(LogEvent),
										record->size() - sizeof(LogEvent));
				}
			}
			(void)inbound.Consume();
		}

		CHECK(logged.size() == 1, "one Log event for the line");
		CHECK(logged.size() == 1 && logged[0] == "pr 0 ts=0 DDA: s=1", "carrying the whole line");
		CHECK(levels.size() == 1 && levels[0] == static_cast<uint8_t>(LogLevel::Info), "at Information");
	}

	void AGoneLinkIsNoLongerTheSink()
	{
		{
			const std::unique_ptr<LinkService> link = CreateUnconnected();
		}

		// Goes to stderr rather than through the destroyed link
		DebugPrintf("after the link\n");

		CapturingSink sink;
		SetLogSink(&sink);
		DebugPrintf("to the new sink\n");
		RemoveLogSink(&sink);
		CHECK(sink.lines.size() == 1, "a sink installed afterwards receives the output");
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
	ALinkPostsEachLineAsAnInformationLogEvent();
	AGoneLinkIsNoLongerTheSink();
	return TestSupport::Summarise("debug log");
}
