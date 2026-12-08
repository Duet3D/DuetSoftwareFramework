/*
 * MoveProfile.h
 *
 * The velocity profile of one move: how long it accelerates, holds and decelerates, and how far it
 * travels in each of those phases.
 *
 * In RepRapFirmware this is PrepParams, declared inside DDA.h and filled by DDA::Prepare. It is
 * pulled out into its own type here because on this side it is the interface between three
 * otherwise-unrelated things: DDA::Prepare produces it, SegmentBuilder turns it into the segment
 * chains that position tracking walks, and ScheduleMoveBuilder puts it on the wire for the
 * controller to fan out to the boards. Two of those three have no reason to know what a DDA is.
 *
 * Every field here has a counterpart in the ScheduleMove packet, so the wire format is a re-encoding
 * of this rather than a second description of the same move. ScheduleMoveBuilder::SendPacket copies
 * them across one at a time, narrowing motioncalc_t to the float the packet carries.
 *
 * Units throughout are step clocks and millimetres, i.e. speed is mm per step clock and
 * acceleration mm per step clock squared. SegmentBuilder scales to steps per drive as it goes.
 */

#ifndef SRC_MOTION_MOVEPROFILE_H_
#define SRC_MOTION_MOVEPROFILE_H_

#include <Config/MachineLimits.h>

namespace Duet::Sbc::Motion
{
	struct MoveProfile
	{
		uint32_t accelClocks = 0;
		uint32_t steadyClocks = 0;
		uint32_t decelClocks = 0;

		motioncalc_t acceleration = 0; // always positive
		motioncalc_t deceleration = 0; // always negative, matching the firmware's convention

		motioncalc_t totalDistance = 0;
		motioncalc_t accelDistance = 0;		 // distance at the end of the acceleration phase
		motioncalc_t decelStartDistance = 0; // distance at which deceleration begins

		motioncalc_t startSpeed = 0;
		motioncalc_t topSpeed = 0;
		motioncalc_t endSpeed = 0;

		[[nodiscard]] constexpr uint32_t TotalClocks() const noexcept
		{
			return accelClocks + steadyClocks + decelClocks;
		}

		// Distance travelled `clocks` after the move started: none before it starts, and the whole
		// move after it ends
		[[nodiscard]] constexpr motioncalc_t DistanceAt(int32_t clocks) const noexcept
		{
			static_assert(!SUPPORT_S_CURVE, "an S-curve profile also needs its jerk terms here");
			constexpr auto half = (motioncalc_t)0.5;
			if (clocks <= 0)
			{
				return 0;
			}
			if ((uint32_t)clocks < accelClocks)
			{
				const auto t = (motioncalc_t)clocks;
				return (startSpeed + (half * acceleration * t)) * t;
			}
			if ((uint32_t)clocks < accelClocks + steadyClocks)
			{
				return accelDistance + (topSpeed * (motioncalc_t)((uint32_t)clocks - accelClocks));
			}
			if ((uint32_t)clocks < TotalClocks())
			{
				const auto t = (motioncalc_t)((uint32_t)clocks - accelClocks - steadyClocks);
				return decelStartDistance + ((topSpeed + (half * deceleration * t)) * t);
			}
			return totalDistance;
		}
	};
} // namespace Duet::Sbc::Motion

#endif /* SRC_MOTION_MOVEPROFILE_H_ */
