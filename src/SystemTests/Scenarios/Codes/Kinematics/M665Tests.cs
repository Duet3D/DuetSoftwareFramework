using System;
using System.IO;
using System.Threading.Tasks;
using DuetAPI.ObjectModel;
using NUnit.Framework;
using static System.FormattableString;
using static SystemTests.Scenarios.Codes.Compensation.XyzSetup;

namespace SystemTests.Scenarios.Codes.Kinematics;

/// <summary>M665, the delta geometry</summary>
[TestFixture]
[GCode("M665")]
public class M665Tests : BenchFixture
{
    /// <summary>
    /// M665 with L switches to delta kinematics and writes the delta geometry, including the axis
    /// limits derived from B and H, and clears the homed flags
    /// </summary>
    /// <remarks>
    /// GCodes2.cpp case 665 (mode switch when L is seen and the kinematics is not delta, then
    /// SetAllAxesNotHomed) and LinearDeltaKinematics::Configure in
    /// Movement/Kinematics/LinearDeltaKinematics.cpp: B sets X/Y minima to -printRadius and maxima
    /// to printRadius, H sets the Z maximum. OM fields from the LinearDeltaKinematics tables in
    /// the same file, name "delta" from LinearDeltaKinematics::GetName(true)
    /// </remarks>
    [Category("KnownGap")]
    [Test]
    public async Task M665ConfiguresDeltaGeometry()
    {
        await using Bench bench = await StartXyzAsync();
        DcsTestHost host = bench.Host;

        Assert.That(await host.ReadModelAsync(model => model.Move.Axes[2].Homed), Is.True, "the config's G92 homed Z");

        await host.ExecuteCodeAsync("M665 L300 R150 B120 H350 X0.5 Y-0.5 Z0.25");
        KinematicsName name = await host.ReadModelAsync(model => model.Move.Kinematics.Name);
        double towerCount = await host.ReadModelAsync(model => ((DeltaKinematics)model.Move.Kinematics).Towers.Count);
        Assert.Multiple(() =>
        {
            Assert.That(name, Is.EqualTo(KinematicsName.LinearDelta), "M665 L switches to a linear delta (RRF GCodes2.cpp case 665)");
            Assert.That(towerCount, Is.EqualTo(3), "a single L value gives three towers (RRF numTowers)");
        });

        double deltaRadius = await host.ReadModelAsync(model => ((DeltaKinematics)model.Move.Kinematics).DeltaRadius);
        double printRadius = await host.ReadModelAsync(model => ((DeltaKinematics)model.Move.Kinematics).PrintRadius);
        double homedHeight = await host.ReadModelAsync(model => ((DeltaKinematics)model.Move.Kinematics).HomedHeight);
        double diagonal0 = await host.ReadModelAsync(model => ((DeltaKinematics)model.Move.Kinematics).Towers[0].Diagonal);
        double diagonal2 = await host.ReadModelAsync(model => ((DeltaKinematics)model.Move.Kinematics).Towers[2].Diagonal);
        double angle0 = await host.ReadModelAsync(model => ((DeltaKinematics)model.Move.Kinematics).Towers[0].AngleCorrection);
        double angle1 = await host.ReadModelAsync(model => ((DeltaKinematics)model.Move.Kinematics).Towers[1].AngleCorrection);
        double xMin = await host.ReadModelAsync(model => model.Move.Axes[0].Min);
        double xMax = await host.ReadModelAsync(model => model.Move.Axes[0].Max);
        double zMax = await host.ReadModelAsync(model => model.Move.Axes[2].Max);
        bool zHomed = await host.ReadModelAsync(model => model.Move.Axes[2].Homed);
        Assert.Multiple(() =>
        {
            Assert.That(deltaRadius, Is.EqualTo(150).Within(1e-3), "M665 R sets move.kinematics.deltaRadius");
            Assert.That(printRadius, Is.EqualTo(120).Within(1e-3), "M665 B sets move.kinematics.printRadius");
            Assert.That(homedHeight, Is.EqualTo(350).Within(1e-3), "M665 H sets move.kinematics.homedHeight");
            Assert.That(diagonal0, Is.EqualTo(300).Within(1e-3), "M665 L sets move.kinematics.towers[0].diagonal");
            Assert.That(diagonal2, Is.EqualTo(300).Within(1e-3), "M665 L propagates to move.kinematics.towers[2].diagonal");
            Assert.That(angle0, Is.EqualTo(0.5).Within(1e-3), "M665 X sets move.kinematics.towers[0].angleCorrection");
            Assert.That(angle1, Is.EqualTo(-0.5).Within(1e-3), "M665 Y sets move.kinematics.towers[1].angleCorrection");
            Assert.That(xMin, Is.EqualTo(-120).Within(1e-3), "M665 B sets move.axes[0].min to -printRadius (RRF LinearDeltaKinematics::Configure case 665)");
            Assert.That(xMax, Is.EqualTo(120).Within(1e-3), "M665 B sets move.axes[0].max to printRadius");
            Assert.That(zMax, Is.EqualTo(350).Within(1e-3), "M665 H sets move.axes[2].max to the homed height");
            Assert.That(zHomed, Is.False, "M665 clears the homed flags (RRF SetAllAxesNotHomed)");
        });
    }

    /// <summary>The print radius (M665 B) of <see cref="Delta"/>, mm</summary>
    private const float PrintRadius = 100.0f;

    /// <summary>A linear delta whose towers all take 80 steps per mm, with the limits applied and nothing homed</summary>
    private static readonly ConfigPart Delta = Invariant($"M92 X80 Y80 Z80\nM665 L300 R150 B{PrintRadius} H300\nM564 S1 H0");

    /// <summary>The height a delta test starts at once G92 has homed the towers, mm</summary>
    private const float StartZ = 10.0f;

    /// <summary>A delta of <see cref="Delta"/>, homed by G92 at the centre and <see cref="StartZ"/></summary>
    private static async Task<Bench> StartDeltaAsync(params ConfigPart[] extra)
    {
        Bench bench = await Bench.StartAsync([Machines.Xyz, Delta, .. extra]);
        await bench.Host.ExecuteCodeAsync(Invariant($"G92 X0 Y0 Z{StartZ}"));
        return bench;
    }

    /// <summary>Send a code and wait for the moves it queued to finish</summary>
    private static async Task<string> MoveAsync(Bench bench, string code)
    {
        string reply = await bench.Host.ExecuteCodeAsync(code);
        await bench.Host.ExecuteCodeAsync("M400");
        return reply;
    }

    /// <summary>An axis' machine position once it has settled at the expected value, or its last reading</summary>
    private static Task<double> MachinePositionAsync(Bench bench, int axis, double expected)
        => bench.Host.SettledNumberAsync(model => model.Move.Axes[axis].MachinePosition, expected, 0.01);

    /// <summary>On a delta with the limits applied, a move past the print radius is refused</summary>
    /// <remarks>
    /// RRF truth: LinearDeltaKinematics::LimitPosition scales X and Y onto the M665 B radius when applyM208Limits, and
    /// DoStraightMove refuses an absolute move that was limited. Seen on the emulation bench: with B100, G1 X120 is "target
    /// position outside machine limits" and the effector stays at the centre. Only the refusal is checked, as the wording
    /// is G1's
    /// </remarks>
    [Test]
    public async Task OnADeltaAMovePastThePrintRadiusIsRefused()
    {
        await using Bench bench = await StartDeltaAsync();

        string reply = await MoveAsync(bench, Invariant($"G1 X{PrintRadius + 20} F6000"));

        Assert.Multiple(async () =>
        {
            Assert.That(reply, Reply.IsError());
            Assert.That(await MachinePositionAsync(bench, 0, 0.0), Is.EqualTo(0.0).Within(0.01));
        });
    }

    /// <summary>On a delta with the limits applied, a relative move past the print radius stops on it</summary>
    /// <remarks>
    /// RRF truth: a relative move is clamped rather than refused while M564 R is 1. Seen on the emulation bench: with B100,
    /// G91 G1 X120 ends at X100
    /// </remarks>
    [Test]
    public async Task OnADeltaARelativeMovePastThePrintRadiusStopsOnIt()
    {
        await using Bench bench = await StartDeltaAsync();
        await bench.Host.ExecuteCodeAsync("G91");

        string reply = await MoveAsync(bench, Invariant($"G1 X{PrintRadius + 20} F6000"));

        Assert.Multiple(async () =>
        {
            Assert.That(reply, Reply.IsEmpty);
            Assert.That(await MachinePositionAsync(bench, 0, PrintRadius), Is.EqualTo(PrintRadius).Within(0.01));
        });
    }

    /// <summary>On a delta with the limits off, a move past the print radius runs</summary>
    /// <remarks>
    /// RRF truth: the print radius applies only with applyM208Limits. Seen on the emulation bench: with B100 and M564 S0,
    /// G1 X0 Y120 reaches Y120
    /// </remarks>
    [Test]
    public async Task OnADeltaWithTheLimitsOffAMovePastThePrintRadiusRuns()
    {
        await using Bench bench = await StartDeltaAsync("M564 S0");

        string reply = await MoveAsync(bench, Invariant($"G1 Y{PrintRadius + 20} F6000"));

        Assert.Multiple(async () =>
        {
            Assert.That(reply, Reply.IsEmpty);
            Assert.That(await MachinePositionAsync(bench, 1, PrintRadius + 20), Is.EqualTo(PrintRadius + 20).Within(0.01));
        });
    }

    /// <summary>On a delta, a move below the M208 Z minimum is refused</summary>
    /// <remarks>
    /// RRF truth: LinearDeltaKinematics::LimitPosition raises Z to AxisMinimum(Z) when applyM208Limits. Seen on the
    /// emulation bench: at Z10, G1 Z-5 is "target position outside machine limits" and Z stays at 10
    /// </remarks>
    [Test]
    public async Task OnADeltaAMoveBelowTheZMinimumIsRefused()
    {
        await using Bench bench = await StartDeltaAsync();

        string reply = await MoveAsync(bench, "G1 Z-5 F6000");

        Assert.Multiple(async () =>
        {
            Assert.That(reply, Reply.IsError());
            Assert.That(await MachinePositionAsync(bench, 2, StartZ), Is.EqualTo(StartZ).Within(0.01));
        });
    }

    /// <summary>On a delta, lowering the Z minimum with M208 lets Z go lower</summary>
    /// <remarks>Seen on the emulation bench: after M208 S1 Z-10, G1 Z-5 reaches Z-5</remarks>
    [Test]
    [Category("KnownGap")]
    public async Task OnADeltaLoweringTheZMinimumLetsZGoLower()
    {
        await using Bench bench = await StartDeltaAsync();
        await bench.Host.ExecuteCodeAsync("M208 S1 Z-10");

        string reply = await MoveAsync(bench, "G1 Z-5 F6000");

        Assert.Multiple(async () =>
        {
            Assert.That(reply, Reply.IsEmpty);
            Assert.That(await MachinePositionAsync(bench, 2, -5.0), Is.EqualTo(-5.0).Within(0.01));
        });
    }

    /// <summary>On a delta, the M208 X and Y limits do not hold the effector: the print radius does</summary>
    /// <remarks>
    /// RRF truth: LinearDeltaKinematics::LimitPosition applies M208 only to Z and to the axes after the towers
    /// (LimitPositionFromAxis from numTowers). Seen on the emulation bench: after M208 X-10:10, G1 X50 reaches X50
    /// </remarks>
    [Test]
    public async Task OnADeltaTheM208XLimitsDoNotHoldTheEffector()
    {
        await using Bench bench = await StartDeltaAsync();
        await bench.Host.ExecuteCodeAsync("M208 X-10:10");

        string reply = await MoveAsync(bench, "G1 X50 F6000");

        Assert.Multiple(async () =>
        {
            Assert.That(reply, Reply.IsEmpty);
            Assert.That(await MachinePositionAsync(bench, 0, 50.0), Is.EqualTo(50.0).Within(0.01));
        });
    }

    /// <summary>On a delta, an axis beyond the towers is held to its M208 limits</summary>
    /// <remarks>
    /// RRF truth: LimitPositionFromAxis limits the axes after the towers. Seen on the emulation bench: with a U axis homed by
    /// G92, after M208 U0:50, G1 U100 is "target position outside machine limits" and U stays at 0
    /// </remarks>
    [Test]
    [Category("KnownGap")]
    public async Task OnADeltaAnAxisBeyondTheTowersIsHeldToItsLimits()
    {
        await using Bench bench = await Bench.StartAsync(Machines.Xyzu, Delta);
        await bench.Host.ExecuteCodeAsync(Invariant($"G92 X0 Y0 Z{StartZ} U0"));
        await bench.Host.ExecuteCodeAsync("M208 U0:50");

        string reply = await MoveAsync(bench, "G1 U100 F6000");

        Assert.Multiple(async () =>
        {
            Assert.That(reply, Reply.IsError());
            Assert.That(await MachinePositionAsync(bench, Machines.UAxis, 0.0), Is.EqualTo(0.0).Within(0.01));
        });
    }
}
