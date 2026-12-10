// A value published to other threads without a lock. Readers never block a writer and never wait for
// one to finish: a reader whose copy a write overlapped copies again. That is what a real-time thread
// that publishes needs, and what a managed thread that reads needs too, since it may be stopped by a
// garbage collection in the middle of a read.
//
// Writers on different threads take turns: each claims the write by moving the sequence from even to
// odd itself, so two of them cannot interleave and leave it odd for good.
#pragma once

#include <atomic>
#include <cstdint>
#include <type_traits>

namespace Duet::Sbc
{

	template <typename T> class SeqLock
	{
		static_assert(std::is_trivially_copyable_v<T>, "a reader copies the value while it may be changing");

	  public:
		void Write(const T& value) noexcept
		{
			Update([&value](T& published) noexcept { published = value; });
		}

		// Change the published value in place, for a writer that fills in a large value field by field
		template <typename Change> void Update(Change&& change) noexcept
		{
			uint32_t sequence = m_sequence.load(std::memory_order_relaxed);
			while ((sequence & 1U) != 0 ||
				   !m_sequence.compare_exchange_weak(sequence, sequence + 1, std::memory_order_acquire,
													 std::memory_order_relaxed))
			{
				if ((sequence & 1U) != 0)
				{
					sequence = m_sequence.load(std::memory_order_relaxed);
				}
			}
			std::atomic_thread_fence(std::memory_order_release);
			change(m_value);
			std::atomic_thread_fence(std::memory_order_release);
			m_sequence.store(sequence + 2, std::memory_order_release);
		}

		[[nodiscard]] T Read() const noexcept
		{
			return Read([](const T& value) noexcept { return value; });
		}

		// What `copy` returns from the published value. It is run again if a write overlapped it, so it
		// must only copy, and must not act on what it copies
		template <typename Copy> [[nodiscard]] auto Read(Copy&& copy) const noexcept
		{
			for (;;)
			{
				const uint32_t before = m_sequence.load(std::memory_order_acquire);
				if ((before & 1U) == 0)
				{
					auto result = copy(m_value);
					std::atomic_thread_fence(std::memory_order_acquire);
					if (m_sequence.load(std::memory_order_relaxed) == before)
					{
						return result;
					}
				}
			}
		}

	  private:
		std::atomic<uint32_t> m_sequence{0};
		T m_value{};
	};

} // namespace Duet::Sbc
