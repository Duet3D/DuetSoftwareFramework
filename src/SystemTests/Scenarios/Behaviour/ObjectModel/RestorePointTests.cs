using System.Linq;
using System.Threading.Tasks;
using NUnit.Framework;

namespace SystemTests.Scenarios.Behaviour.ObjectModel;

/// <summary>The restore points in <c>state.restorePoints</c> and <c>move.motionSystems[].restorePoints</c></summary>
[TestFixture]
public class RestorePointTests : BenchFixture
{
    /// <summary>What every restore point reads before anything has saved one: per point, its coordinates, feed rate, G command, tool and fan</summary>
    private static readonly (float[] Coords, float FeedRate, int GCommandNumber, int ToolNumber, float FanPwm)[] Initial =
        [.. Enumerable.Repeat((new float[3], 3000.0f, -1, -1, 0.0f), DuetControlServer.Motion.RestorePoint.NumVisible)];

    /// <summary>
    /// Every visible restore point is in the object model from start-up, with a zero coordinate for each axis, RRF's
    /// default feed rate, no G command and no tool, and the deprecated copy in <c>state</c> agrees
    /// </summary>
    /// <remarks>
    /// RRF RestorePoint::Init (RestorePoint.cpp), published by RawMove.cpp and RepRap.cpp from boot. Regression:
    /// om-default
    /// </remarks>
    [Test]
    public async Task RestorePointsArePublishedFromStartUp()
    {
        await using Bench bench = await Bench.StartAsync(Machines.Xyz);

#pragma warning disable CS0618
        Assert.That(await bench.Host.ReadModelAsync(model => model.Move.MotionSystems[0].RestorePoints
                                                        .Select(point => (point.Coords.ToArray(), point.FeedRate, point.GCommandNumber, point.ToolNumber, point.FanPwm)).ToArray()),
                    Is.EqualTo(Initial), "move.motionSystems[0].restorePoints");
        Assert.That(await bench.Host.ReadModelAsync(model => model.State.RestorePoints
                                                        .Select(point => (point.Coords.ToArray(), point.FeedRate, point.GCommandNumber, point.ToolNumber, point.FanPwm)).ToArray()),
                    Is.EqualTo(Initial), "state.restorePoints");
#pragma warning restore CS0618
    }

    /// <summary>A machine with no axes yet still has its restore points, with no coordinates</summary>
    /// <remarks>RRF sizes RestorePoint's coords by GetVisibleAxes()</remarks>
    [Test]
    public async Task RestorePointsExistBeforeAnyAxis()
    {
        await using Bench bench = await Bench.StartAsync();

        Assert.That(await bench.Host.ReadModelAsync(model => model.Move.MotionSystems[0].RestorePoints.Select(point => point.Coords.Count).ToArray()),
                    Is.EqualTo(Enumerable.Repeat(0, DuetControlServer.Motion.RestorePoint.NumVisible)));
    }

    /// <summary>An axis M584 creates gets a coordinate in every restore point, and one M584 P hides loses it</summary>
    /// <remarks>RRF RestorePoint.cpp sizes <c>coords</c> by <c>GetVisibleAxes()</c>; testcases/drivers/m584-hide-axis.yaml</remarks>
    [Test]
    public async Task RestorePointsFollowTheVisibleAxes()
    {
        string uDriver = Expansion.Driver(Machines.DriverBoard, Machines.EDriver);
        await using Bench bench = await Bench.StartAsync(Machines.Xyz);

        Task<int[]> CoordinateCountsAsync()
            => bench.Host.ReadModelAsync(model => model.Move.MotionSystems[0].RestorePoints.Select(point => point.Coords.Count).ToArray());

        await bench.Host.ExecuteCodeAsync($"M584 U{uDriver}");
        Assert.That(await CoordinateCountsAsync(), Is.EqualTo(Enumerable.Repeat(4, DuetControlServer.Motion.RestorePoint.NumVisible)),
                    "U adds a coordinate");

        await bench.Host.ExecuteCodeAsync("M584 P2");
        Assert.That(await CoordinateCountsAsync(), Is.EqualTo(Enumerable.Repeat(2, DuetControlServer.Motion.RestorePoint.NumVisible)),
                    "P2 leaves X and Y");
    }
}
