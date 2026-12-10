// SeqLock: a value published by one thread at a time and read by any thread without blocking. A
// reader must never see part of one write and part of another, however the writes and reads overlap.
#include "TestSupport.h"

#include <Platform/SeqLock.h>

#include <array>
#include <atomic>
#include <cstdint>
#include <thread>

using Duet::Sbc::SeqLock;

namespace
{
	// Every element holds the same number, so a torn read shows as elements that disagree
	struct Stamped
	{
		std::array<uint64_t, 16> copies{};
	};

	Stamped StampedWith(uint64_t n) noexcept
	{
		Stamped s;
		s.copies.fill(n);
		return s;
	}

	bool IsWhole(const Stamped& s) noexcept
	{
		for (const uint64_t copy : s.copies)
		{
			if (copy != s.copies[0])
			{
				return false;
			}
		}
		return true;
	}

	void TestReadsWhatWasWritten()
	{
		SeqLock<Stamped> lock;
		CHECK(lock.Read().copies[0] == 0, "a value never written reads as its default");

		lock.Write(StampedWith(7));
		CHECK(lock.Read().copies[15] == 7, "a write is read back whole");

		lock.Update([](Stamped& s) noexcept { s.copies[3] = 9; });
		CHECK(lock.Read().copies[3] == 9, "an update changes the value in place");
		CHECK(lock.Read().copies[4] == 7, "and leaves the rest of it");

		const uint64_t part = lock.Read([](const Stamped& s) noexcept { return s.copies[3]; });
		CHECK(part == 9, "a reader may copy out only the part it wants");
	}

	// Two writers taking turns, as StepTimer's are, against a reader that checks every value it sees
	void TestReadersNeverSeeATornWrite()
	{
		SeqLock<Stamped> lock;
		std::atomic<bool> stop{false};
		auto writer = [&](uint64_t first)
		{
			for (uint64_t n = first; !stop.load(std::memory_order_relaxed); n += 2)
			{
				lock.Write(StampedWith(n));
			}
		};
		std::thread evens(writer, 0);
		std::thread odds(writer, 1);

		bool allWhole = true;
		for (int i = 0; i < 200000; ++i)
		{
			allWhole = allWhole && IsWhole(lock.Read());
		}
		stop.store(true);
		evens.join();
		odds.join();
		CHECK(allWhole, "every read is one write's value, whole");
	}
} // namespace

int main()
{
	TestReadsWhatWasWritten();
	TestReadersNeverSeeATornWrite();
	return TestSupport::Summarise("seqlock");
}
