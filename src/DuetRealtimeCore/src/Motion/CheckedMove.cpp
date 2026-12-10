/*
 * CheckedMove.cpp - see CheckedMove.h.
 */

#include "CheckedMove.h"

#include <cmath>

namespace Duet::Sbc::Motion
{
	std::optional<DriveLocation> Locate(const CheckedMove& move, size_t drive, uint32_t when) noexcept
	{
		if (drive >= maxAxesPlusExtruders || (move.drives & (1U << drive)) == 0)
		{
			return std::nullopt;
		}

		const motioncalc_t total = move.profile.totalDistance;
		const motioncalc_t fraction =
			(total > 0) ? move.profile.DistanceAt((int32_t)(when - move.startTime)) / total : (motioncalc_t)0;
		return DriveLocation{
			(int32_t)lrintf(move.boardSteps[drive] * fraction),
			move.startEndpoints[drive] + (int32_t)lrintf((motioncalc_t)move.endpointChanges[drive] * fraction)};
	}

	void CheckedMoveLog::Record(const CheckedMove& move) noexcept
	{
		m_moves.Update(
			[&move](Moves& kept) noexcept
			{
				kept.newest = (kept.newest + 1) % numKept;
				kept.moves[kept.newest] = move;
			});
	}

	std::optional<DriveLocation> CheckedMoveLog::Locate(uint32_t moveId, size_t drive, uint32_t when) const noexcept
	{
		const std::optional<CheckedMove> move = m_moves.Read(
			[moveId](const Moves& kept) noexcept -> std::optional<CheckedMove>
			{
				// Newest first, so that 0 finds the move recorded last
				for (size_t age = 0; age < numKept; ++age)
				{
					const CheckedMove& candidate = kept.moves[(kept.newest + numKept - age) % numKept];
					if (candidate.moveId != 0 && (moveId == 0 || candidate.moveId == moveId))
					{
						return candidate;
					}
				}
				return std::nullopt;
			});
		return move.has_value() ? Motion::Locate(*move, drive, when) : std::nullopt;
	}
} // namespace Duet::Sbc::Motion
