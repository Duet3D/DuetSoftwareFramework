using System.Threading.Tasks;
using NUnit.Framework;

namespace SystemTests.Scenarios.Codes.Motion;

/// <summary>G2 and G3, arcs, as the M208 limits hold them</summary>
/// <remarks>
/// RRF truth (GCodes.cpp, 3.7-dev): DoArcMove checks the arc's end with Kinematics::LimitPosition and refuses it with
/// "target position outside machine limits" if it would be limited, relative or not; ReadMove checks the end of each
/// segment as the arc is cut up, and at the first one outside the limits stops the arc there, reports "intermediate
/// position outside machine limits" and aborts the job (GCodes4.cpp, waitingForSegmentedMoveToGo). As for straight moves,
/// only homed axes are limited, and only with M564 S1
/// </remarks>
[TestFixture]
[GCode("G2", "G3")]
public class G2G3Tests : BenchFixture
{
    /// <summary>Limits of 0 to 50 in X and Y, applied to moves</summary>
    private const string Limited = "M208 X0:50 Y0:50\nM564 S1 H0";

    /// <summary>Send a code and wait for the moves it queued to finish</summary>
    private static async Task<string> MoveAsync(Bench bench, string code)
    {
        string reply = await bench.Host.ExecuteCodeAsync(code);
        await bench.Host.ExecuteCodeAsync("M400");
        return reply;
    }

    /// <summary>An axis' machine position once it has settled at the expected value, or its last reading</summary>
    private static Task<double> MachinePositionAsync(Bench bench, int axis, double expected)
        => bench.Host.SettledNumberAsync(model => model.Move.Axes[axis].MachinePosition, expected, 1e-3);

    /// <summary>An axis' machine position once the machine has stopped</summary>
    private static Task<double> MachinePositionAsync(Bench bench, int axis)
        => bench.Host.SettledNumberAsync(model => model.Move.Axes[axis].MachinePosition);

    /// <summary>A homed bench with <see cref="Limited"/>, moved to X10 Y25, the start of every arc here</summary>
    private static async Task<Bench> StartAtArcStartAsync(params ConfigPart[] extra)
    {
        Bench bench = await Bench.StartAsync([Machines.Xyz, Limited, Machines.Xyz.Homed, .. extra]);
        await MoveAsync(bench, "G1 X10 Y25 F6000");
        return bench;
    }

    /// <summary>An arc inside the limits runs to its end</summary>
    /// <remarks>Seen on the emulation bench: from X10 Y25, G2 X40 Y25 I15 J0 ends at X40 Y25</remarks>
    [Test]
    [Category("KnownGap")]
    public async Task AnArcInsideTheLimitsRuns()
    {
        await using Bench bench = await StartAtArcStartAsync();

        string reply = await MoveAsync(bench, "G2 X40 Y25 I15 J0");

        Assert.Multiple(async () =>
        {
            Assert.That(reply, Reply.IsEmpty);
            Assert.That(await MachinePositionAsync(bench, 0, 40.0), Is.EqualTo(40.0).Within(1e-3));
            Assert.That(await MachinePositionAsync(bench, 1, 25.0), Is.EqualTo(25.0).Within(1e-3));
        });
    }

    /// <summary>An arc that would end past a limit is refused, and nothing moves</summary>
    /// <remarks>
    /// Seen on the emulation bench: with M208 X0:50, from X10 Y25, G2 X60 Y25 I25 J0 is "target position outside machine
    /// limits" and the machine stays at X10 Y25. Only the refusal is checked, as the wording is the arc code's
    /// </remarks>
    [TestCase("G2")]
    [TestCase("G3")]
    [Category("KnownGap")]
    public async Task AnArcEndingPastALimitIsRefused(string code)
    {
        await using Bench bench = await StartAtArcStartAsync();

        string reply = await MoveAsync(bench, $"{code} X60 Y25 I25 J0");

        Assert.Multiple(async () =>
        {
            Assert.That(reply, Reply.IsError());
            Assert.That(await MachinePositionAsync(bench, 0, 10.0), Is.EqualTo(10.0).Within(1e-3));
            Assert.That(await MachinePositionAsync(bench, 1, 25.0), Is.EqualTo(25.0).Within(1e-3));
        });
    }

    /// <summary>A relative arc that would end past a limit is refused too, not stopped at the limit as G1 would be</summary>
    /// <remarks>
    /// RRF truth: DoArcMove has no clamping for relative moves (M564 R). Seen on the emulation bench: with G91, from X10 Y25,
    /// G2 X50 Y0 I25 J0 is "target position outside machine limits" and the machine stays at X10
    /// </remarks>
    [Test]
    [Category("KnownGap")]
    public async Task ARelativeArcEndingPastALimitIsRefused()
    {
        await using Bench bench = await StartAtArcStartAsync();
        await bench.Host.ExecuteCodeAsync("G91");

        string reply = await MoveAsync(bench, "G2 X50 Y0 I25 J0");

        Assert.Multiple(async () =>
        {
            Assert.That(reply, Reply.IsError());
            Assert.That(await MachinePositionAsync(bench, 0, 10.0), Is.EqualTo(10.0).Within(1e-3));
        });
    }

    /// <summary>An arc that ends inside the limits but passes outside them stops where it would leave, as an error</summary>
    /// <remarks>
    /// Seen on the emulation bench: after M208 Y0:35, from X10 Y25, G2 X40 Y25 I15 J0, which rises to Y40, is "intermediate
    /// position outside machine limits"; the machine stops at about X13.8 Y34.98, the last segment end inside the limit
    /// </remarks>
    [Test]
    [Category("KnownGap")]
    public async Task AnArcLeavingTheLimitsStopsWhereItWouldLeave()
    {
        await using Bench bench = await StartAtArcStartAsync();
        await bench.Host.ExecuteCodeAsync("M208 Y0:35");

        string reply = await MoveAsync(bench, "G2 X40 Y25 I15 J0");
        double x = await MachinePositionAsync(bench, 0);
        double y = await MachinePositionAsync(bench, 1);

        Assert.Multiple(() =>
        {
            Assert.That(reply, Reply.IsError());
            Assert.That(y, Is.InRange(25.0, 35.0), "the arc rose no higher than the limit");
            Assert.That(x, Is.InRange(10.0, 25.0), "and stopped on its way up, short of the top at X25");
        });
    }

    /// <summary>In a job, an arc that leaves the limits aborts the job</summary>
    /// <remarks>
    /// RRF truth: GCodes4.cpp, waitingForSegmentedMoveToGo, calls AbortPrint when an arc stopped outside the limits. The
    /// emulation bench does not run jobs here, so this rests on the source
    /// </remarks>
    [Test]
    [Category("KnownGap")]
    public async Task InAJobAnArcLeavingTheLimitsAbortsTheJob()
    {
        await using Bench bench = await Bench.With(Machines.Xyz, Limited, Machines.Xyz.Homed, "M208 Y0:35\nglobal after = 0\n")
                                             .WithSd(sd => sd.WriteGCode("job.gcode", "G1 X10 Y25 F6000\nG2 X40 Y25 I15 J0\nset global.after = 1\n"))
                                             .StartAsync();

        await bench.Host.ExecuteCodeAsync("M32 \"0:/gcodes/job.gcode\"");
        await bench.Host.WaitForModelAsync(model => model.Job.LastFileName, "0:/gcodes/job.gcode", "the job to end");

        Assert.That(await bench.Host.GlobalAsync("after"), Is.Zero, "the line after the arc did not run");
    }

    /// <summary>With the limits off, an arc may end past them</summary>
    /// <remarks>Seen on the emulation bench: after M564 S0, from X10 Y25, G2 X60 Y25 I25 J0 ends at X60</remarks>
    [Test]
    [Category("KnownGap")]
    public async Task WithTheLimitsOffAnArcMayEndPastThem()
    {
        await using Bench bench = await StartAtArcStartAsync("M564 S0");

        string reply = await MoveAsync(bench, "G2 X60 Y25 I25 J0");

        Assert.Multiple(async () =>
        {
            Assert.That(reply, Reply.IsEmpty);
            Assert.That(await MachinePositionAsync(bench, 0, 60.0), Is.EqualTo(60.0).Within(1e-3));
        });
    }

    /// <summary>An arc on axes that are not homed is not held to the limits</summary>
    /// <remarks>
    /// RRF truth: DoArcMove and ReadMove limit only the axes in axesVirtuallyHomed; with M564 H0 an arc may run before
    /// homing. Seen on the emulation bench: with M564 S1 H0 and nothing homed, from X10 Y25, G2 X60 Y25 I25 J0 ends at X60
    /// </remarks>
    [Test]
    [Category("KnownGap")]
    public async Task AnArcOnAxesNotHomedIsNotHeldToTheLimits()
    {
        await using Bench bench = await Bench.StartAsync(Machines.Xyz, Limited);
        await MoveAsync(bench, "G1 X10 Y25 F6000");

        string reply = await MoveAsync(bench, "G2 X60 Y25 I25 J0");

        Assert.Multiple(async () =>
        {
            Assert.That(reply, Reply.IsEmpty);
            Assert.That(await MachinePositionAsync(bench, 0, 60.0), Is.EqualTo(60.0).Within(1e-3));
        });
    }
}
