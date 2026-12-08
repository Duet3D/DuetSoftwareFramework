// CheckedMove: where each drive of a move that checks endstops was at any moment of it, from the
// record taken when the move was prepared.
#include "TestSupport.h"

#include <Motion/CheckedMove.h>

#include <cstdint>
#include <optional>

using Duet::Sbc::Motion::CheckedMove;
using Duet::Sbc::Motion::CheckedMoveLog;
using Duet::Sbc::Motion::DriveLocation;
using Duet::Sbc::Motion::MoveProfile;

namespace
{
	constexpr size_t xDrive = 0;
	constexpr size_t yDrive = 1;

	// 100 clocks accelerating to 0.1 mm/clock over 5 mm, 200 cruising over 20 mm, 100 decelerating over 5 mm
	MoveProfile TrapezoidProfile() noexcept
	{
		MoveProfile p;
		p.accelClocks = 100;
		p.steadyClocks = 200;
		p.decelClocks = 100;
		p.acceleration = 0.001F;
		p.deceleration = -0.001F;
		p.totalDistance = 30.0F;
		p.accelDistance = 5.0F;
		p.decelStartDistance = 25.0F;
		p.startSpeed = 0.0F;
		p.topSpeed = 0.1F;
		p.endSpeed = 0.0F;
		return p;
	}

	// X moves 3000 steps from 500, which is 100 steps per mm of the profile
	CheckedMove XMove(uint32_t moveId, uint32_t startTime) noexcept
	{
		CheckedMove move;
		move.moveId = moveId;
		move.startTime = startTime;
		move.profile = TrapezoidProfile();
		move.drives = 1U << xDrive;
		move.startEndpoints[xDrive] = 500;
		move.endpointChanges[xDrive] = 3000;
		move.boardSteps[xDrive] = 3000.0F;
		return move;
	}

	void TestDistanceFollowsEachPhase()
	{
		const MoveProfile p = TrapezoidProfile();
		CHECK_NEAR(p.DistanceAt(-5), 0.0, 1e-6, "nothing before the move starts");
		CHECK_NEAR(p.DistanceAt(0), 0.0, 1e-6, "nothing at the start");
		CHECK_NEAR(p.DistanceAt(50), 1.25, 1e-4, "half way through the acceleration");
		CHECK_NEAR(p.DistanceAt(100), 5.0, 1e-4, "the acceleration distance as the cruise starts");
		CHECK_NEAR(p.DistanceAt(200), 15.0, 1e-4, "half way through the cruise");
		CHECK_NEAR(p.DistanceAt(350), 28.75, 1e-4, "half way through the deceleration");
		CHECK_NEAR(p.DistanceAt(400), 30.0, 1e-4, "the whole move at its end");
		CHECK_NEAR(p.DistanceAt(100000), 30.0, 1e-4, "and long after it");

		MoveProfile moving = p;
		moving.startSpeed = 0.05F;
		moving.accelClocks = 50;
		moving.accelDistance = 3.75F;
		CHECK_NEAR(moving.DistanceAt(20), 1.2, 1e-4, "a move that starts moving adds its start speed");
	}

	void TestLocatesADriveThroughTheMove()
	{
		const CheckedMove move = XMove(7, 1000);

		std::optional<DriveLocation> at = Locate(move, xDrive, 1000);
		CHECK(at.has_value() && at->stepsTaken == 0 && at->endpoint == 500, "where the move starts");

		at = Locate(move, xDrive, 1050);
		CHECK(at.has_value() && at->stepsTaken == 125 && at->endpoint == 625, "part way through the acceleration");

		at = Locate(move, xDrive, 1200);
		CHECK(at.has_value() && at->stepsTaken == 1500 && at->endpoint == 2000, "half way through the cruise");

		at = Locate(move, xDrive, 5000);
		CHECK(at.has_value() && at->stepsTaken == 3000 && at->endpoint == 3500, "the whole move after it ends");

		at = Locate(move, xDrive, 900);
		CHECK(at.has_value() && at->stepsTaken == 0 && at->endpoint == 500, "a trigger before the move started takes nothing");

		CHECK(!Locate(move, yDrive, 1200).has_value(), "a drive the move does not move is not located");
		CHECK(!Locate(move, maxAxesPlusExtruders, 1200).has_value(), "nor is a drive that does not exist");
	}

	void TestStepsAreWhatTheBoardsWereSent()
	{
		// Backlash compensation adds steps the planner's endpoint does not count
		CheckedMove move = XMove(7, 1000);
		move.boardSteps[xDrive] = 3010.0F;
		const std::optional<DriveLocation> at = Locate(move, xDrive, 1200);
		CHECK(at.has_value() && at->stepsTaken == 1505 && at->endpoint == 2000,
			  "the boards' steps include the backlash, the endpoint does not");

		CheckedMove reverse = XMove(8, 1000);
		reverse.endpointChanges[xDrive] = -3000;
		reverse.boardSteps[xDrive] = -3000.0F;
		const std::optional<DriveLocation> back = Locate(reverse, xDrive, 1200);
		CHECK(back.has_value() && back->stepsTaken == -1500 && back->endpoint == -1000, "a move in reverse");
	}

	void TestTimesWrapWithTheStepClock()
	{
		const CheckedMove move = XMove(7, 0xFFFFFF00U);
		const std::optional<DriveLocation> at = Locate(move, xDrive, 0xFFFFFF00U + 200U);
		CHECK(at.has_value() && at->stepsTaken == 1500, "a move that runs across the clock's wrap");
	}

	void TestTheLogFindsAMoveById()
	{
		CheckedMoveLog log;
		CHECK(!log.Locate(0, xDrive, 1200).has_value(), "an empty log locates nothing");

		for (uint32_t id = 1; id <= CheckedMoveLog::numKept + 1; ++id)
		{
			CheckedMove move = XMove(id, 1000 * id);
			move.startEndpoints[xDrive] = (int32_t)(10000 * id);
			log.Record(move);
		}

		std::optional<DriveLocation> at = log.Locate(2, xDrive, 2200);
		CHECK(at.has_value() && at->endpoint == 20000 + 1500, "a move recorded earlier is found by its id");

		at = log.Locate(0, xDrive, 5200);
		CHECK(at.has_value() && at->endpoint == 50000 + 1500, "id 0 finds the move recorded last");

		CHECK(!log.Locate(1, xDrive, 1200).has_value(), "the oldest move has made way for the newest");
		CHECK(!log.Locate(99, xDrive, 1200).has_value(), "an id never recorded is not found");
	}
} // namespace

int main()
{
	TestDistanceFollowsEachPhase();
	TestLocatesADriveThroughTheMove();
	TestStepsAreWhatTheBoardsWereSent();
	TestTimesWrapWithTheStepClock();
	TestTheLogFindsAMoveById();
	return TestSupport::Summarise("checked_move");
}
