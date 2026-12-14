// A log sink for the tests: keeps every line handed to it, with its level, so a test can check what
// the library logged. Install it on the calling thread with Duet::Sbc::ThreadLogSink.

#ifndef TESTS_CAPTURINGLOG_H_
#define TESTS_CAPTURINGLOG_H_

#include <Platform/Log.h>

#include <string>
#include <string_view>
#include <vector>

namespace TestSupport
{
	class CapturingLog final : public Duet::Sbc::LogSink
	{
	  public:
		std::vector<std::string> lines;
		std::vector<Duet::Sbc::LogLevel> levels;

		void WriteLine(Duet::Sbc::LogLevel level, std::string_view line) noexcept override
		{
			lines.emplace_back(line);
			levels.push_back(level);
		}
	};
} // namespace TestSupport

#endif /* TESTS_CAPTURINGLOG_H_ */
