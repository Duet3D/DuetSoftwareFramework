/*
 * CheckedMove.h
 *
 * Where each drive of a move that checks endstops was at any moment of it.
 *
 * The controller stops such a move when an endstop fires, and the boards are then told how many steps
 * each stopped driver should have taken by the trigger (CanMessageRevertPosition). Only this side can
 * say, because it planned the move. A move that checks endstops is isolated - not input-shaped and not
 * overlapping another - so each drive's path is its share of the move's profile, which is what the
 * boards themselves compute from the ScheduleMove packet. Evaluating that profile at the trigger is
 * RepRapFirmware's DriveMovement::GetNetStepsTakenThisMove, which it documents as valid only for
 * isolated moves.
 *
 * The record is taken when the move is prepared and never changes, so the answer depends neither on how
 * far the motion thread has got through the move nor on which thread asks.
 */

#ifndef SRC_MOTION_CHECKEDMOVE_H_
#define SRC_MOTION_CHECKEDMOVE_H_

#include <Motion/MoveProfile.h>
#include <Platform/SeqLock.h>

#include <array>
#include <cstddef>
#include <cstdint>
#include <optional>

namespace Duet::Sbc::Motion
{
	struct CheckedMove
	{
		uint32_t moveId = 0;
		uint32_t startTime = 0; // movement timebase
		MoveProfile profile;
		uint32_t drives = 0; // bitmap of the logical drives the move moves

		// Each drive's endpoint in microsteps where the move starts, and what the move changes it by
		// along the path the drive takes: across the wrap where a continuous rotation axis takes the
		// shortcut, so the start plus the change may lie outside one rotation
		int32_t startEndpoints[maxAxesPlusExtruders]{};
		int32_t endpointChanges[maxAxesPlusExtruders]{};

		// What the boards were told to step, which backlash compensation makes differ from the
		// endpoint change
		motioncalc_t boardSteps[maxAxesPlusExtruders]{};
	};

	// Where a drive was at some moment of a checked move
	struct DriveLocation
	{
		int32_t stepsTaken; // since the move started, as its boards count them
		int32_t endpoint;	// in microsteps, as the planner counts them
	};

	// Where `drive` was at `when` in the movement timebase, or nothing if `move` does not move it
	[[nodiscard]] std::optional<DriveLocation> Locate(const CheckedMove& move, size_t drive, uint32_t when) noexcept;

	// The checked moves prepared most recently. More than one, because the next checked move may be
	// prepared before the stop report for the last one has been handled.
	class CheckedMoveLog
	{
	  public:
		static constexpr size_t numKept = 4;

		// Keep a move, in place of the oldest. Motion thread only.
		void Record(const CheckedMove& move) noexcept;

		// Where `drive` was at `when` in the movement timebase during move `moveId`, or during the
		// move recorded last if `moveId` is 0. Nothing if no move kept has that id or it does not move
		// `drive`. Any thread.
		[[nodiscard]] std::optional<DriveLocation> Locate(uint32_t moveId, size_t drive, uint32_t when) const noexcept;

	  private:
		struct Moves
		{
			std::array<CheckedMove, numKept> moves{};
			size_t newest = 0;
		};
		SeqLock<Moves> m_moves;
	};
} // namespace Duet::Sbc::Motion

#endif /* SRC_MOTION_CHECKEDMOVE_H_ */
