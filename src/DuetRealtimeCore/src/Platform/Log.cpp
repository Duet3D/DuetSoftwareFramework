/*
 * Log.cpp - see Log.h.
 */

#include <Platform/Log.h>

#include <cstdarg>

#include <algorithm>
#include <array>
#include <atomic>
#include <cstdio>

namespace
{
	std::atomic<Duet::Sbc::LogSink*> logSink{nullptr};

	// Long enough for one DebugPrintf fragment; anything longer is truncated rather than allocated
	// for, because this runs on the motion thread
	constexpr size_t maxFragmentLength = 256;

	// Long enough for the widest DDA::DebugPrint line. A longer line is handed over in pieces rather
	// than lost
	constexpr size_t maxLineLength = 512;

	// The line a thread is part-way through writing. Per thread, because the motion thread and the
	// managed threads calling the C API write lines at the same time
	struct PendingLine
	{
		std::array<char, maxLineLength> text{};
		size_t length = 0;
	};
	thread_local PendingLine pendingLine;

	void Flush(PendingLine& line) noexcept
	{
		const std::string_view text(line.text.data(), line.length);
		line.length = 0;

		Duet::Sbc::LogSink* const sink = logSink.load(std::memory_order_acquire);
		if (sink != nullptr)
		{
			sink->WriteLine(text);
		}
		else
		{
			std::fwrite(text.data(), 1, text.size(), stderr);
			std::fputc('\n', stderr);
		}
	}

	void Emit(const char* fmt, va_list args) noexcept
	{
		std::array<char, maxFragmentLength> fragment{};
		const int written = vsnprintf(fragment.data(), fragment.size(), fmt, args);
		if (written < 0)
		{
			return;
		}

		PendingLine& line = pendingLine;
		const size_t length = std::min(static_cast<size_t>(written), fragment.size() - 1);
		for (size_t i = 0; i < length; ++i)
		{
			const char c = fragment[i];
			if (c == '\n')
			{
				Flush(line);
				continue;
			}
			if (line.length == line.text.size())
			{
				Flush(line);
			}
			line.text[line.length++] = c;
		}
	}
} // namespace

void Duet::Sbc::SetLogSink(LogSink* sink) noexcept
{
	logSink.store(sink, std::memory_order_release);
}

void Duet::Sbc::RemoveLogSink(LogSink* sink) noexcept
{
	LogSink* expected = sink;
	(void)logSink.compare_exchange_strong(expected, nullptr, std::memory_order_acq_rel);
}

void Duet::Sbc::LogMessage(const char* fmt, ...) noexcept
{
	va_list args;
	va_start(args, fmt);
	Emit(fmt, args);
	va_end(args);
}

void DebugPrintf(const char* fmt, ...) noexcept
{
	va_list args;
	va_start(args, fmt);
	Emit(fmt, args);
	va_end(args);
}
