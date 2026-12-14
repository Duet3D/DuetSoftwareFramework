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

	// The sink of a thread a handle owns, which takes precedence over logSink
	thread_local Duet::Sbc::LogSink* threadSink = nullptr;

	// Long enough for one DebugPrintf fragment; anything longer is truncated, and ends its line, rather
	// than allocated for, because this runs on the motion thread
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
		Duet::Sbc::LogLevel level = Duet::Sbc::LogLevel::Debug;
	};
	thread_local PendingLine pendingLine;

	void Flush(PendingLine& line) noexcept
	{
		const std::string_view text(line.text.data(), line.length);
		const Duet::Sbc::LogLevel level = line.level;
		line.length = 0;
		line.level = Duet::Sbc::LogLevel::Debug;

		Duet::Sbc::LogSink* const sink = (threadSink != nullptr) ? threadSink : logSink.load(std::memory_order_acquire);
		if (sink != nullptr)
		{
			sink->WriteLine(level, text);
		}
		else
		{
			std::fwrite(text.data(), 1, text.size(), stderr);
			std::fputc('\n', stderr);
		}
	}

	void Emit(Duet::Sbc::LogLevel level, const char* fmt, va_list args) noexcept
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
			// Per character, because each flush resets it
			line.level = std::max(line.level, level);
		}

		// The part cut off may have held the newline, so a truncated fragment ends its line rather than
		// letting the next line run on into it
		if (static_cast<size_t>(written) > length && line.length != 0)
		{
			Flush(line);
		}
	}
} // namespace

bool Duet::Sbc::InstallLogSink(LogSink* sink) noexcept
{
	LogSink* expected = nullptr;
	return logSink.compare_exchange_strong(expected, sink, std::memory_order_acq_rel);
}

void Duet::Sbc::RemoveLogSink(LogSink* sink) noexcept
{
	LogSink* expected = sink;
	(void)logSink.compare_exchange_strong(expected, nullptr, std::memory_order_acq_rel);
}

Duet::Sbc::ThreadLogSink::ThreadLogSink(LogSink& sink) noexcept
	: m_previous(threadSink)
{
	threadSink = &sink;
}

Duet::Sbc::ThreadLogSink::~ThreadLogSink()
{
	threadSink = m_previous;
}

void Duet::Sbc::LogMessage(const char* fmt, ...) noexcept
{
	va_list args;
	va_start(args, fmt);
	Emit(LogLevel::Info, fmt, args);
	va_end(args);
}

void Duet::Sbc::LogWarning(const char* fmt, ...) noexcept
{
	va_list args;
	va_start(args, fmt);
	Emit(LogLevel::Warning, fmt, args);
	va_end(args);
}

void Duet::Sbc::LogError(const char* fmt, ...) noexcept
{
	va_list args;
	va_start(args, fmt);
	Emit(LogLevel::Error, fmt, args);
	va_end(args);
}

void DebugPrintf(const char* fmt, ...) noexcept
{
	va_list args;
	va_start(args, fmt);
	Emit(Duet::Sbc::LogLevel::Info, fmt, args);
	va_end(args);
}
