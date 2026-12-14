// Standalone validation of duet::sbc::RingBuffer: framing, wrap/skip-marker, full-ring rejection,
// and a threaded producer/consumer soak that checks every record arrives intact and in order.
#include "TestSupport.h"

#include <Platform/RingBuffer.h>

#include <atomic>
#include <cassert>
#include <cstdio>
#include <cstring>
#include <optional>
#include <random>
#include <string>
#include <string_view>
#include <thread>
#include <vector>

using Duet::Sbc::AsBytes;
using Duet::Sbc::ByteSpan;
using Duet::Sbc::RingBuffer;

// Text as bytes, so the tests can keep writing string literals at a byte-oriented ring
static ByteSpan Bytes(std::string_view text)
{
	return AsBytes(text.data(), text.size());
}

static bool ReadOne(RingBuffer& r, std::string& out)
{
	const std::optional<ByteSpan> record = r.Peek();
	if (!record.has_value())
	{
		return false;
	}
	out.assign(reinterpret_cast<const char*>(record->data()), record->size());
	r.Consume();
	return true;
}

static void TestBasicFraming()
{
	RingBuffer r(1024);
	std::string out;
	CHECK(!ReadOne(r, out), "empty ring must not yield a record");

	CHECK(r.Write(Bytes("hello")), "write hello");
	CHECK(r.Write(Bytes("world!!")), "write world");
	CHECK(ReadOne(r, out) && out == "hello", "first record round-trips");
	CHECK(ReadOne(r, out) && out == "world!!", "second record round-trips");
	CHECK(!ReadOne(r, out), "ring drained");
}

static void TestScattered()
{
	RingBuffer r(1024);
	const uint32_t hdr = 0xDEADBEEF;
	const std::string_view body = "payload";
	const ByteSpan frags[2] = {AsBytes(hdr), Bytes(body)};
	CHECK(r.WriteScattered(frags), "scattered write");

	const std::optional<ByteSpan> record = r.Peek();
	CHECK(record.has_value(), "peek scattered");
	if (!record.has_value())
	{
		return;
	}
	CHECK(record->size() == sizeof(hdr) + body.size(), "scattered length");
	uint32_t got = 0;
	std::memcpy(&got, record->data(), sizeof(got));
	CHECK(got == 0xDEADBEEF, "scattered header intact");
	CHECK(std::memcmp(record->subspan(sizeof(hdr)).data(), body.data(), body.size()) == 0, "scattered body intact");
	r.Consume();
}

// Force many wraps through a small ring, draining as we go.
static void TestWrapAround()
{
	RingBuffer r(128);
	std::string out;
	for (int i = 0; i < 5000; i++)
	{
		const std::string payload(1 + (i % 40), static_cast<char>('a' + (i % 26)));
		CHECK(r.Write(Bytes(payload)), "wrap write");
		CHECK(ReadOne(r, out), "wrap read");
		CHECK(out == payload, "wrap payload intact");
	}
}

// Interleave several outstanding records so head/tail chase each other around the wrap.
static void TestWrapWithBacklog()
{
	RingBuffer r(256);
	std::vector<std::string> pending;
	std::string out;
	std::mt19937 rng(1234);
	for (int i = 0; i < 20000; i++)
	{
		if ((rng() % 2) == 0)
		{
			const std::string payload(1 + (rng() % 30), static_cast<char>('A' + (i % 26)));
			if (r.Write(Bytes(payload)))
			{
				pending.push_back(payload);
			}
		}
		else if (!pending.empty())
		{
			CHECK(ReadOne(r, out), "backlog read");
			CHECK(out == pending.front(), "backlog order/content");
			pending.erase(pending.begin());
		}
	}
	while (!pending.empty())
	{
		CHECK(ReadOne(r, out), "drain read");
		CHECK(out == pending.front(), "drain order/content");
		pending.erase(pending.begin());
	}
	CHECK(!ReadOne(r, out), "fully drained");
}

static void TestFullRingRejects()
{
	RingBuffer r(64);
	int written = 0;
	while (r.Write(Bytes("0123456789")))
	{
		written++;
		if (written > 100)
			break;
	}
	// `if (!(cond))`, not in this expression
	// NOLINTNEXTLINE(readability-simplify-boolean-expr) - the negation is inside CHECK's
	CHECK(written > 0 && written <= 100, "ring accepts then rejects");
	CHECK(r.DroppedRecords() > 0, "overrun counted");

	// After draining, writes must succeed again
	std::string out;
	while (ReadOne(r, out))
	{
	}
	CHECK(r.Write(Bytes("0123456789")), "ring reusable after drain");

	// A record larger than the ring is always rejected
	const std::string huge(1000, 'x');
	CHECK(!r.Write(Bytes(huge)), "oversized record rejected");
}

// One producer, one consumer, checking every record arrives in order and intact.
static void TestThreadedSoak()
{
	RingBuffer r(4096);
	constexpr int kRecords = 200000;
	std::atomic<bool> done{false};
	std::atomic<int> produced{0};

	std::thread producer(
		[&]
		{
			std::mt19937 rng(99);
			for (int i = 0; i < kRecords;)
			{
				const size_t len = 4 + (rng() % 60);
				std::vector<uint8_t> payload(len);
				std::memcpy(payload.data(), &i, sizeof(i));
				for (size_t j = sizeof(i); j < len; j++)
				{
					payload[j] = static_cast<uint8_t>(i + j);
				}
				if (r.Write(payload))
				{
					i++;
					produced.fetch_add(1);
				}
				else
				{
					std::this_thread::yield();
				}
			}
			done.store(true);
		});

	int expected = 0;
	while (expected < kRecords)
	{
		const std::optional<ByteSpan> record = r.Peek();
		if (record.has_value())
		{
			int seq = 0;
			std::memcpy(&seq, record->data(), sizeof(seq));
			if (seq != expected)
			{
				std::printf("FAIL: soak out of order, got %d expected %d\n", seq, expected);
				++TestSupport::failures;
				r.Consume();
				break;
			}
			bool bodyOk = true;
			for (size_t j = sizeof(seq); j < record->size(); j++)
			{
				if ((*record)[j] != static_cast<uint8_t>(seq + j))
				{
					bodyOk = false;
					break;
				}
			}
			if (!bodyOk)
			{
				std::printf("FAIL: soak payload corrupt at record %d\n", seq);
				++TestSupport::failures;
				r.Consume();
				break;
			}
			r.Consume();
			expected++;
		}
		else if (done.load() && r.IsEmpty())
		{
			break;
		}
	}
	producer.join();
	// The contract under contention: a full ring rejects the write (and counts it), the producer
	// retries, and nothing is lost. Rejections are expected here -- the producer deliberately outruns
	// the consumer -- so only delivery is asserted, not the absence of rejections.
	CHECK(expected == kRecords, "soak received every record");
}

// BytesFree drives the motion engine's decision to stop preparing moves, so it has to stay honest
// after the write position has wrapped past the read position - where the obvious head-minus-tail
// arithmetic underflows, because these are positions in the buffer rather than counters that only
// ever increase. Reaching that state takes a backlog: the producer has to wrap while the consumer
// is still behind, which is exactly the busy-machine case this figure is consulted in.
void TestBytesFreeSurvivesWrap()
{
	constexpr size_t capacity = 256;
	constexpr size_t payloadSize = 48;
	Duet::Sbc::RingBuffer r(capacity);

	const size_t whenEmpty = r.BytesFree();
	CHECK(whenEmpty > 0, "an empty ring reports free space");
	CHECK(whenEmpty < capacity, "an empty ring keeps back the slack the framing needs");

	const std::vector<uint8_t> payload(payloadSize, 0xA5);

	// Fill most of the buffer, then free just enough at the start for the next write to have to
	// wrap around to it.
	for (int i = 0; i < 4; ++i)
	{
		CHECK(r.Write(payload), "the ring accepts a record while it has room");
	}
	for (int i = 0; i < 2; ++i)
	{
		CHECK(r.Peek().has_value(), "a queued record is there to read");
		r.Consume();
	}

	const size_t freeBeforeWrap = r.BytesFree();
	CHECK(freeBeforeWrap < whenEmpty, "the records still queued count as used");

	// This one cannot fit at the end, so it wraps: the write position is now behind the read one.
	CHECK(r.Write(payload), "a record that does not fit at the end wraps");

	const size_t freeAfterWrap = r.BytesFree();
	CHECK(freeAfterWrap <= capacity, "free space stays within the ring once the write position wraps");
	CHECK(freeAfterWrap < freeBeforeWrap, "the wrapped record counts as used like any other");
	// The one that matters: subtracting positions the wrong way round underflows, and the guard
	// against that turns the underflow into a reported zero. Zero here would stop the motion engine
	// preparing moves and it would never start again, because the ring is not actually full.
	CHECK(freeAfterWrap > 0, "a ring with records still in it reports the space that is left");

	// And it all comes back once the backlog is read.
	while (const std::optional<ByteSpan> record = r.Peek())
	{
		CHECK(record->size() == payloadSize, "records read back at the length they were written");
		r.Consume();
	}
	CHECK(r.IsEmpty(), "the ring drains");
	CHECK(r.BytesFree() == whenEmpty, "a drained ring reports the same free space as a new one");
}

// A producer that writes with a reserve stops short of filling the ring, so the others still fit
static void TestKeepFreeLeavesRoomForOthers()
{
	constexpr size_t capacity = 1024;
	constexpr size_t keepFree = 256;
	RingBuffer r(capacity);
	const std::string payload(28, 'd');
	const ByteSpan fragments[1] = {Bytes(payload)};

	size_t accepted = 0;
	while (r.WriteScattered(fragments, keepFree))
	{
		++accepted;
	}
	CHECK(accepted > 0, "records are accepted while the reserve is untouched");
	CHECK(r.BytesFree() >= keepFree, "the refused record would have eaten into the reserve");

	size_t others = 0;
	while (r.WriteScattered(fragments))
	{
		++others;
	}
	CHECK(others * (RingBuffer::kHeaderSize + payload.size()) >= keepFree - RingBuffer::kHeaderSize,
		  "a write without a reserve uses the room that was kept");

	std::string out;
	size_t read = 0;
	while (ReadOne(r, out))
	{
		++read;
	}
	CHECK(read == accepted + others, "every accepted record reads back");
}

// A record with a reserve that has to wrap gives up the skipped end of the buffer too, which the
// reserve has to count
static void TestKeepFreeCountsTheSkippedEnd()
{
	constexpr size_t capacity = 1024;
	constexpr size_t keepFree = 256;
	RingBuffer r(capacity);
	const std::string small(156, 's');
	for (int i = 0; i < 4; ++i)
	{
		CHECK(r.Write(Bytes(small)), "the backlog is written");
	}
	std::string out;
	for (int i = 0; i < 3; ++i)
	{
		CHECK(ReadOne(r, out), "part of the backlog is read");
	}

	// One record left, with 380 bytes free at the end and 476 at the start: this one only fits at the
	// start, and would leave 76 bytes for the producers the reserve is for
	const std::string large(396, 'd');
	const ByteSpan fragments[1] = {Bytes(large)};
	CHECK(!r.WriteScattered(fragments, keepFree), "a wrap that would eat into the reserve is refused");
	CHECK(r.WriteScattered(fragments), "the same record without a reserve wraps");

	CHECK(ReadOne(r, out) && out == small, "the backlog reads back first");
	CHECK(ReadOne(r, out) && out == large, "then the wrapped record");
	CHECK(r.IsEmpty(), "and nothing else");
}

int main()
{
	TestBasicFraming();
	TestScattered();
	TestWrapAround();
	TestWrapWithBacklog();
	TestFullRingRejects();
	TestBytesFreeSurvivesWrap();
	TestKeepFreeLeavesRoomForOthers();
	TestKeepFreeCountsTheSkippedEnd();
	TestThreadedSoak();
	return TestSupport::Summarise("ring buffer");
}
