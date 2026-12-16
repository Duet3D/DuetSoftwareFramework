using System;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using DuetAPI.ObjectModel;
using DuetControlServer.Link.Protocol.CanMessages;
using NUnit.Framework;

namespace SystemTests.Scenarios.Codes.Motion;

/// <summary>M564, the axis limit flags</summary>
[TestFixture]
[GCode("M564")]
public class M564Tests : BenchFixture
{
    /// <summary>M564 S drives move.limitAxes and H drives move.noMovesBeforeHoming</summary>
    /// <remarks>
    /// RRF GCodes2.cpp case 564 writes limitAxes and noMovesBeforeHoming, which the object model
    /// reports as move.limitAxes and move.noMovesBeforeHoming (Move.cpp table). The bench config
    /// runs M564 H0 S0, so both start false
    /// </remarks>
    [Test]
    public async Task M564SetsLimitFlags()
    {
        await using Bench bench = await Bench.StartAsync(Machines.Xye);

        Assert.Multiple(() =>
        {
            Assert.That(bench.Host.ReadModelAsync(model => model.Move.LimitAxes).Result, Is.False,
                        "the bench config's M564 S0 cleared move.limitAxes");
            Assert.That(bench.Host.ReadModelAsync(model => model.Move.NoMovesBeforeHoming).Result, Is.False,
                        "the bench config's M564 H0 cleared move.noMovesBeforeHoming");
        });

        await bench.Host.ExecuteCodeAsync("M564 S1");
        Assert.Multiple(() =>
        {
            Assert.That(bench.Host.ReadModelAsync(model => model.Move.LimitAxes).Result, Is.True,
                        "M564 S1 sets move.limitAxes (RRF GCodes2.cpp case 564)");
            Assert.That(bench.Host.ReadModelAsync(model => model.Move.NoMovesBeforeHoming).Result, Is.False,
                        "M564 S1 leaves move.noMovesBeforeHoming alone, H was not given (RRF GCodes2.cpp case 564)");
        });

        await bench.Host.ExecuteCodeAsync("M564 H1");
        Assert.Multiple(() =>
        {
            Assert.That(bench.Host.ReadModelAsync(model => model.Move.LimitAxes).Result, Is.True,
                        "M564 H1 leaves move.limitAxes alone, S was not given (RRF GCodes2.cpp case 564)");
            Assert.That(bench.Host.ReadModelAsync(model => model.Move.NoMovesBeforeHoming).Result, Is.True,
                        "M564 H1 sets move.noMovesBeforeHoming (RRF GCodes2.cpp case 564)");
        });

        await bench.Host.ExecuteCodeAsync("M564 S0 H0");
        Assert.Multiple(() =>
        {
            Assert.That(bench.Host.ReadModelAsync(model => model.Move.LimitAxes).Result, Is.False,
                        "M564 S0 clears move.limitAxes (RRF GCodes2.cpp case 564)");
            Assert.That(bench.Host.ReadModelAsync(model => model.Move.NoMovesBeforeHoming).Result, Is.False,
                        "M564 H0 clears move.noMovesBeforeHoming (RRF GCodes2.cpp case 564)");
        });
    }

    /// <summary>Without M564, moves are limited and forbidden before homing</summary>
    /// <remarks>
    /// RRF truth: GCodes::Init (GCodes.cpp) sets limitAxes, limitAxesRelative and noMovesBeforeHoming. Seen on the emulation
    /// bench with a config that has no M564: move.limitAxes and move.noMovesBeforeHoming are both true
    /// </remarks>
    [Test]
    public async Task WithoutM564MovesAreLimitedAndNeedHoming()
    {
        await using Bench bench = await Bench.StartAsync();

        (bool limitAxes, bool noMovesBeforeHoming) = await bench.Host.ReadModelAsync(model => (model.Move.LimitAxes, model.Move.NoMovesBeforeHoming));

        Assert.Multiple(() =>
        {
            Assert.That(limitAxes, Is.True);
            Assert.That(noMovesBeforeHoming, Is.True);
        });
    }

    /// <summary>M564 R sets move.limitAxesRelative, which starts on</summary>
    /// <remarks>
    /// RepRapFirmware keeps M564 R in GCodes::limitAxesRelative, which GCodes::Init sets and its object model does not report
    /// (<see href="https://github.com/Duet3D/RepRapFirmware/blob/25ec27aec3420b730b2f558aa0564a40247503d2/src/Movement/Move.cpp#L186">Move.cpp</see>
    /// has limitAxes and noMovesBeforeHoming only). DSF records it as move.limitAxesRelative, so that every M564 setting can be
    /// read back (rrf-differences.md section 3)
    /// </remarks>
    [Test]
    [RrfDifference]
    public async Task M564RSetsLimitAxesRelative()
    {
        await using Bench bench = await Bench.StartAsync();

        bool initially = await bench.Host.ReadModelAsync(model => model.Move.LimitAxesRelative);
        string off = await bench.Host.ExecuteCodeAsync("M564 R0");
        bool afterR0 = await bench.Host.ReadModelAsync(model => model.Move.LimitAxesRelative);
        string on = await bench.Host.ExecuteCodeAsync("M564 R1");
        bool afterR1 = await bench.Host.ReadModelAsync(model => model.Move.LimitAxesRelative);

        Assert.Multiple(() =>
        {
            Assert.That(initially, Is.True, "relative moves are clamped by default");
            Assert.That(off, Reply.IsEmpty);
            Assert.That(afterR0, Is.False);
            Assert.That(on, Reply.IsEmpty);
            Assert.That(afterR1, Is.True);
        });
    }

    /// <summary>M564 with no parameters reports all three settings</summary>
    /// <remarks>
    /// RRF truth: GCodes2.cpp case 564 reports "Movement outside the bed is [not ]permitted, movement before homing is
    /// [not ]permitted, relative moves are [not ]clamped to the axis limits". Regression: m564-limit-axes and
    /// m564-reject-out-of-range-move. Seen on the emulation bench, starting from a config with no M564
    /// </remarks>
    [TestCase("M564 S1 H1 R1", "Movement outside the bed is not permitted, movement before homing is not permitted, relative moves are clamped to the axis limits")]
    [TestCase("M564 S0", "Movement outside the bed is permitted, movement before homing is not permitted, relative moves are clamped to the axis limits")]
    [TestCase("M564 H0", "Movement outside the bed is not permitted, movement before homing is permitted, relative moves are clamped to the axis limits")]
    [TestCase("M564 R0", "Movement outside the bed is not permitted, movement before homing is not permitted, relative moves are not clamped to the axis limits")]
    public async Task M564ReportsAllThreeSettings(string set, string report)
    {
        await using Bench bench = await Bench.StartAsync();
        await bench.Host.ExecuteCodeAsync(set);

        Assert.That(await bench.Host.ExecuteCodeAsync("M564"), Reply.IsSuccess(report));
    }

    /// <summary>X, Y and Z with the given M564, homed at the origin unless <paramref name="homed"/> is false</summary>
    private static Task<Bench> StartAsync(string m564, bool homed = true)
        => homed ? Bench.StartAsync(Machines.Xyz, m564, Machines.Xyz.Homed) : Bench.StartAsync(Machines.Xyz, m564);

    /// <summary>
    /// The machine position of X and Y once the moves have finished and the object model has reached the given position,
    /// or the last reading when it never does
    /// </summary>
    private static async Task<(double X, double Y)> PositionAsync(Bench bench, double x, double y)
    {
        await bench.Host.ExecuteCodeAsync("M400");
        double atX = await bench.Host.SettledNumberAsync(model => model.Move.Axes[0].MachinePosition, x);
        double atY = await bench.Host.SettledNumberAsync(model => model.Move.Axes[1].MachinePosition, y);
        return (atX, atY);
    }

    /// <summary>With M564 S1, an absolute move past an axis limit is refused, and nothing moves</summary>
    /// <remarks>
    /// RRF truth: DoStraightMove (GCodes.cpp) limits the homed axes the move names, and throws TargetUnreachableText when the
    /// target had to be adjusted and the move is absolute; G0 takes the same path. Seen on the emulation bench with X limited
    /// to 0..200: G1 X250 and G1 X-10 are "G1: target position outside machine limits", G0 X250 is the same for G0, and X
    /// stays at 0
    /// </remarks>
    [TestCase("G1 X250 F6000")]
    [TestCase("G1 X-10 F6000")]
    [TestCase("G0 X250")]
    public async Task AnAbsoluteMovePastALimitIsRefused(string move)
    {
        await using Bench bench = await StartAsync("M564 S1");

        string reply = await bench.Host.ExecuteCodeAsync(move);
        (double x, _) = await PositionAsync(bench, 0.0, 0.0);

        Assert.Multiple(() =>
        {
            Assert.That(reply, Reply.IsError(CodeErrors.TargetUnreachable));
            Assert.That(x, Is.EqualTo(0.0).Within(1e-3), "X did not move");
        });
    }

    /// <summary>With M564 S1, a relative move past an axis limit stops at the limit, and the next one starts from there</summary>
    /// <remarks>
    /// RRF truth: DoStraightMove (GCodes.cpp) clamps an adjusted relative move while limitAxesRelative is set, which it is
    /// by default, and ToolOffsetInverseTransform brings the user position back to the clamped target. Regression:
    /// m564-reject-out-of-range-move. Seen on the emulation bench: from X0, G91 G1 X250 ends at 200, G1 X-50 at 150,
    /// and G1 X-300 at 0
    /// </remarks>
    [Test]
    public async Task ARelativeMovePastALimitStopsAtIt()
    {
        await using Bench bench = await StartAsync("M564 S1");
        await bench.Host.ExecuteCodeAsync("G91");

        string beyondMax = await bench.Host.ExecuteCodeAsync("G1 X250 F6000");
        (double atMax, _) = await PositionAsync(bench, 200.0, 0.0);
        await bench.Host.ExecuteCodeAsync("G1 X-50");
        (double back, _) = await PositionAsync(bench, 150.0, 0.0);
        string beyondMin = await bench.Host.ExecuteCodeAsync("G1 X-300");
        (double atMin, _) = await PositionAsync(bench, 0.0, 0.0);

        Assert.Multiple(() =>
        {
            Assert.That(beyondMax, Reply.IsEmpty);
            Assert.That(atMax, Is.EqualTo(200.0).Within(1e-3), "stopped at the maximum");
            Assert.That(back, Is.EqualTo(150.0).Within(1e-3), "measured from the maximum");
            Assert.That(beyondMin, Reply.IsEmpty);
            Assert.That(atMin, Is.EqualTo(0.0).Within(1e-3), "stopped at the minimum");
        });
    }

    /// <summary>With M564 S1 R0, a relative move past an axis limit is refused like an absolute one</summary>
    /// <remarks>
    /// RRF truth: DoStraightMove (GCodes.cpp) throws for an adjusted relative move when limitAxesRelative is clear.
    /// Regression: m564-reject-out-of-range-move, "Error: G1: target position outside machine limits". Seen on the
    /// emulation bench: from X0, G91 G1 X250 is that error and X stays at 0
    /// </remarks>
    [Test]
    public async Task WithR0ARelativeMovePastALimitIsRefused()
    {
        await using Bench bench = await StartAsync("M564 S1 R0");
        await bench.Host.ExecuteCodeAsync("G91");

        string reply = await bench.Host.ExecuteCodeAsync("G1 X250 F6000");
        (double x, _) = await PositionAsync(bench, 0.0, 0.0);

        Assert.Multiple(() =>
        {
            Assert.That(reply, Reply.IsError(CodeErrors.TargetUnreachable));
            Assert.That(x, Is.EqualTo(0.0).Within(1e-3), "X did not move");
        });
    }

    /// <summary>With M564 S0, moves go past the axis limits</summary>
    /// <remarks>
    /// RRF truth: the Cartesian LimitPosition (Kinematics.cpp) applies the M208 limits only when told to. Seen on the
    /// emulation bench: G1 X250 ends at 250, and G1 X-20 at -20
    /// </remarks>
    [Test]
    public async Task WithS0MovesGoPastTheLimits()
    {
        await using Bench bench = await StartAsync("M564 S0");

        string beyondMax = await bench.Host.ExecuteCodeAsync("G1 X250 F6000");
        (double pastMax, _) = await PositionAsync(bench, 250.0, 0.0);
        string beyondMin = await bench.Host.ExecuteCodeAsync("G1 X-20");
        (double pastMin, _) = await PositionAsync(bench, -20.0, 0.0);

        Assert.Multiple(() =>
        {
            Assert.That(beyondMax, Reply.IsEmpty);
            Assert.That(pastMax, Is.EqualTo(250.0).Within(1e-3));
            Assert.That(beyondMin, Reply.IsEmpty);
            Assert.That(pastMin, Is.EqualTo(-20.0).Within(1e-3));
        });
    }

    /// <summary>With M564 S1, an axis that is not homed is not limited</summary>
    /// <remarks>
    /// RRF truth: DoStraightMove (GCodes.cpp) limits only axesVirtuallyHomed, since an unhomed axis has no known position to
    /// limit. Seen on the emulation bench: after M18, with H0, G1 X260 ends at 260
    /// </remarks>
    [Test]
    public async Task WithS1AnUnhomedAxisIsNotLimited()
    {
        await using Bench bench = await StartAsync("M564 S1 H0", homed: false);

        string reply = await bench.Host.ExecuteCodeAsync("G1 X260 F6000");
        (double x, _) = await PositionAsync(bench, 260.0, 0.0);

        Assert.Multiple(() =>
        {
            Assert.That(reply, Reply.IsEmpty);
            Assert.That(x, Is.EqualTo(260.0).Within(1e-3));
        });
    }

    /// <summary>With M564 S1, an axis already past its limit that the move does not name is left alone</summary>
    /// <remarks>
    /// RRF truth: DoStraightMove (GCodes.cpp) limits only the axes the move names. Seen on the emulation bench: with X
    /// taken to 250 under S0, after M564 S1 a G1 Y10 runs and X stays at 250, while G1 X240 is refused
    /// </remarks>
    [Test]
    public async Task WithS1AnAxisTheMoveDoesNotNameIsNotLimited()
    {
        await using Bench bench = await StartAsync("M564 S0");
        await bench.Host.ExecuteCodeAsync("G1 X250 F6000");
        await bench.Host.ExecuteCodeAsync("M400");
        await bench.Host.ExecuteCodeAsync("M564 S1");

        string yOnly = await bench.Host.ExecuteCodeAsync("G1 Y10");
        (double x, double y) = await PositionAsync(bench, 250.0, 10.0);
        string xToo = await bench.Host.ExecuteCodeAsync("G1 X240");

        Assert.Multiple(() =>
        {
            Assert.That(yOnly, Reply.IsEmpty);
            Assert.That(x, Is.EqualTo(250.0).Within(1e-3), "X stays where it was");
            Assert.That(y, Is.EqualTo(10.0).Within(1e-3));
            Assert.That(xToo, Reply.IsError(CodeErrors.TargetUnreachable), "a move naming X is limited again");
        });
    }

    /// <summary>With M564 H1, a move is refused while an axis it names is not homed, and nothing moves</summary>
    /// <remarks>
    /// RRF truth: DoStraightMove (GCodes.cpp) throws "insufficient axes homed" when CheckEnoughAxesHomed finds a named axis
    /// that must be homed and is not; G0 takes the same path. Seen on the emulation bench with nothing homed: G1 X10, G1 Y10
    /// and G0 X10 are refused; after G92 X0 homes X, G1 X20 Y5 is refused because Y is not homed, and X stays at 0
    /// </remarks>
    [TestCase("G1 X10 F6000")]
    [TestCase("G1 Y10 F6000")]
    [TestCase("G0 X10")]
    [TestCase("G92 X0\nG1 X20 Y5 F6000")]
    public async Task WithH1AMoveOfAnUnhomedAxisIsRefused(string codes)
    {
        await using Bench bench = await StartAsync("M564 S1 H1", homed: false);
        string[] lines = codes.Split('\n');
        foreach (string line in lines[..^1])
        {
            await bench.Host.ExecuteCodeAsync(line);
        }

        string reply = await bench.Host.ExecuteCodeAsync(lines[^1]);
        (double x, double y) = await PositionAsync(bench, 0.0, 0.0);

        Assert.Multiple(() =>
        {
            Assert.That(reply, Reply.IsError(CodeErrors.InsufficientAxesHomed));
            Assert.That(x, Is.EqualTo(0.0).Within(1e-3), "X did not move");
            Assert.That(y, Is.EqualTo(0.0).Within(1e-3), "Y did not move");
        });
    }

    /// <summary>With M564 H1, a move of individual motors still runs before homing</summary>
    /// <remarks>
    /// RRF truth: DoStraightMove (GCodes.cpp) checks homing only for an ordinary move (moveType 0), so G1 H2 is not refused.
    /// Seen on the emulation bench: with nothing homed, G1 H2 X5 ends at 5
    /// </remarks>
    [Test]
    public async Task WithH1AMotorMoveRunsBeforeHoming()
    {
        await using Bench bench = await StartAsync("M564 H1", homed: false);

        string reply = await bench.Host.ExecuteCodeAsync("G1 H2 X5 F6000");
        (double x, _) = await PositionAsync(bench, 5.0, 0.0);

        Assert.Multiple(() =>
        {
            Assert.That(reply, Reply.IsEmpty);
            Assert.That(x, Is.EqualTo(5.0).Within(1e-3));
        });
    }

    /// <summary>The kinematics that ignore M564 H, each with a move of X and of Z</summary>
    private static readonly TestCaseData[] KinematicsThatNeedHoming =
    [
        new("M665 L300 R150 B120 H350", "G1 X1 F600") { TestName = "{m}(linear delta, X)" },
        new("M665 L300 R150 B120 H350", "G1 Z1 F600") { TestName = "{m}(linear delta, Z)" },
        new("M669 K10", "G1 X1 F600") { TestName = "{m}(rotary delta, X)" },
        new("M669 K10", "G1 Z1 F600") { TestName = "{m}(rotary delta, Z)" },
        new("M669 K4 P300 D250 A-90:90 B-135:135 C0:0:0 S100 X300 Y0", "G1 X1 F600") { TestName = "{m}(SCARA, X)" },
        new("M669 K4 P300 D250 A-90:90 B-135:135 C0:0:0 S100 X300 Y0", "G1 Z1 F600") { TestName = "{m}(SCARA, Z)" },
        new("M669 K7 A400 F600 H50 R30:150 S100 T0.2", "G1 X1 F600") { TestName = "{m}(polar, X)" },
        new("M669 K7 A400 F600 H50 R30:150 S100 T0.2", "G1 Z1 F600") { TestName = "{m}(polar, Z)" },
        new("M669 K9 X-25:25 Y0:0 P100:100 D100:100", "G1 X1 F600") { TestName = "{m}(five-bar SCARA, X)" },
        new("M669 K9 X-25:25 Y0:0 P100:100 D100:100", "G1 Z1 F600") { TestName = "{m}(five-bar SCARA, Z)" },
        new($"M584 U{Expansion.Driver(Machines.DriverBoard, Machines.ADriver)}\nM92 U80\nM669 K6", "G1 X1 F600") { TestName = "{m}(Hangprinter, X)" },
        new($"M584 U{Expansion.Driver(Machines.DriverBoard, Machines.ADriver)}\nM92 U80\nM669 K6", "G1 Z1 F600") { TestName = "{m}(Hangprinter, Z)" },
    ];

    /// <summary>Deltas, SCARAs, polar machines and Hangprinters refuse moves before homing even with M564 H0</summary>
    /// <remarks>
    /// RRF truth: the MustBeHomedAxes of LinearDeltaKinematics, RotaryDeltaKinematics, FiveBarScaraKinematics and
    /// HangprinterKinematics ignore the M564 H setting and ask for X, Y and Z whenever any of them moves; those of
    /// ScaraKinematics and PolarKinematics ask for X and Y with either, and for every other axis that moves. Only the
    /// default for Cartesian machines follows H. Seen on the emulation bench: with M564 H0 and nothing homed, G1 X1 and
    /// G1 Z1 are "insufficient axes homed" on each
    /// </remarks>
    [TestCaseSource(nameof(KinematicsThatNeedHoming))]
    public async Task NonCartesianMachinesRefuseMovesBeforeHomingWhateverH(string kinematics, string move)
    {
        await using Bench bench = await Bench.StartAsync(Machines.Xyz, "M564 H0", kinematics);

        Assert.That(await bench.Host.ExecuteCodeAsync(move), Reply.IsError(CodeErrors.InsufficientAxesHomed));
    }

    /// <summary>M564 during a move answers at once and leaves the move, and the position it ends at, alone</summary>
    /// <remarks>
    /// RRF truth: GCodes2.cpp case 564 only sets limitAxes, noMovesBeforeHoming and limitAxesRelative; it neither waits for
    /// standstill nor touches the moves queued. Seen on the emulation bench: M564 S1 sent while G1 X250 F600 is running,
    /// under S0, answers at once, the move ends at X250, and a G1 Y10 after it leaves X at 250
    /// </remarks>
    [Test]
    public async Task M564DuringAMoveLeavesTheMoveAlone()
    {
        using SteppedTimeline timeline = new();
        await using Bench bench = await Bench.With(Machines.Xyz, "M564 S0", Machines.Xyz.Homed).SteppedBy(timeline).StartAsync();
        await timeline.WhileRunningAsync(() => bench.Host.ExecuteCodeAsync("G90"));
        await bench.Host.ExecuteCodeAsync("G1 X250 F6000");

        Task<string> m564 = bench.Host.ExecuteCodeAsync("M564 S1");
        await Task.Delay(StandstillWaits.Settle);
        bool answeredWhileMoving = m564.IsCompleted;
        string reply = await timeline.WhileRunningAsync(() => m564);
        await timeline.WhileRunningAsync(() => bench.Host.ExecuteCodeAsync("M400"));
        double x = await bench.Host.SettledNumberAsync(model => model.Move.Axes[0].MachinePosition, 250.0);

        Assert.Multiple(() =>
        {
            Assert.That(answeredWhileMoving, Is.True, "M564 does not wait for the move");
            Assert.That(reply, Reply.IsEmpty);
            Assert.That(x, Is.EqualTo(250.0).Within(1e-3), "the move ends where it was going");
        });
    }

    /// <summary>With M564 S1, the limits apply to the machine position, after the workplace offset</summary>
    /// <remarks>
    /// RRF truth: DoStraightMove (GCodes.cpp) adds the workplace offset to the user coordinates before LimitPosition checks
    /// the machine coordinates. Seen on the emulation bench with X limited to 0..200 and "G10 L2 P1 X50" in G54: G1 X180,
    /// which is machine X230, is "target position outside machine limits", and G1 X140 ends at machine X190
    /// </remarks>
    [Test]
    public async Task WithS1TheLimitsApplyToTheMachinePosition()
    {
        await using Bench bench = await StartAsync("M564 S1");
        await bench.Host.ExecuteCodeAsync("G10 L2 P1 X50");
        await bench.Host.ExecuteCodeAsync("G54");

        string past = await bench.Host.ExecuteCodeAsync("G1 X180 F6000");
        (double refused, _) = await PositionAsync(bench, 0.0, 0.0);
        string within = await bench.Host.ExecuteCodeAsync("G1 X140");
        (double moved, _) = await PositionAsync(bench, 190.0, 0.0);

        Assert.Multiple(() =>
        {
            Assert.That(past, Reply.IsError(CodeErrors.TargetUnreachable), "user X180 is machine X230");
            Assert.That(refused, Is.EqualTo(0.0).Within(1e-3), "X did not move");
            Assert.That(within, Reply.IsEmpty);
            Assert.That(moved, Is.EqualTo(190.0).Within(1e-3), "user X140 is machine X190");
        });
    }

    /// <summary>With M564 H1, a relative babystep is refused while its axis is not homed; an absolute one, or H0, lets it through</summary>
    /// <remarks>
    /// RRF truth: GCodes2.cpp case 290 calls CheckEnoughAxesHomed and answers "insufficient axes homed" for a relative
    /// babystep (no R0) when it fails. Seen on the emulation bench with nothing homed and M564 H1: M290 Z0.1 is that error,
    /// and M290 R0 Z0.1 sets move.axes[2].babystep to 0.1; with H0, M290 Z0.1 adds to it
    /// </remarks>
    [Test]
    public async Task WithH1ARelativeBabystepIsRefusedWhileItsAxisIsUnhomed()
    {
        await using Bench bench = await StartAsync("M564 H1", homed: false);

        string relative = await bench.Host.ExecuteCodeAsync("M290 Z0.1");
        double afterRefusal = await bench.Host.ReadModelAsync(model => model.Move.Axes[2].Babystep);
        string absolute = await bench.Host.ExecuteCodeAsync("M290 R0 Z0.1");
        double afterAbsolute = await bench.Host.ReadModelAsync(model => model.Move.Axes[2].Babystep);
        await bench.Host.ExecuteCodeAsync("M564 H0");
        string withH0 = await bench.Host.ExecuteCodeAsync("M290 Z0.1");
        double afterH0 = await bench.Host.ReadModelAsync(model => model.Move.Axes[2].Babystep);

        Assert.Multiple(() =>
        {
            Assert.That(relative, Reply.IsError(CodeErrors.InsufficientAxesHomed));
            Assert.That(afterRefusal, Is.EqualTo(0.0).Within(1e-3), "nothing babystepped");
            Assert.That(absolute, Reply.IsEmpty);
            Assert.That(afterAbsolute, Is.EqualTo(0.1).Within(1e-3));
            Assert.That(withH0, Reply.IsEmpty);
            Assert.That(afterH0, Is.EqualTo(0.2).Within(1e-3));
        });
    }

    /// <summary>M564 takes any value above 0 as on, and 0 or below as off</summary>
    /// <remarks>
    /// RRF truth: GCodes2.cpp case 564 sets each flag to GetIValue() &gt; 0. Seen on the emulation bench: after M564 S0 H0,
    /// M564 S2 H2 turns both on, and M564 S-1 H-1 turns them off again
    /// </remarks>
    [TestCase("M564 S0 H0", "M564 S2 H2", true)]
    [TestCase("M564 S1 H1", "M564 S-1 H-1", false)]
    public async Task AnyValueAboveZeroIsOn(string from, string set, bool on)
    {
        await using Bench bench = await Bench.StartAsync(from);

        string reply = await bench.Host.ExecuteCodeAsync(set);
        (bool limitAxes, bool noMovesBeforeHoming) = await bench.Host.ReadModelAsync(model => (model.Move.LimitAxes, model.Move.NoMovesBeforeHoming));

        Assert.Multiple(() =>
        {
            Assert.That(reply, Reply.IsEmpty);
            Assert.That(limitAxes, Is.EqualTo(on));
            Assert.That(noMovesBeforeHoming, Is.EqualTo(on));
        });
    }

    /// <summary>With M564 H1, a move is refused while the axis the tool maps it to is not homed</summary>
    /// <remarks>
    /// RRF truth: DoStraightMove (GCodes.cpp) checks homing on realAxesMoving, which takes the current tool's X, Y and Z
    /// maps, not the letters the move names. Seen on the emulation bench with T0 defined by "M563 P0 X3", so X moves U:
    /// with X homed and U not, G1 X10 is "insufficient axes homed"; after G92 U0 it moves U to 10 and leaves X at 0
    /// </remarks>
    [Test]
    public async Task WithH1AMoveIsRefusedWhileTheToolsMappedAxisIsNotHomed()
    {
        string idex = $"M584 U{Expansion.Driver(Machines.DriverBoard, Machines.ADriver)}\nM92 U80\nM208 U0:200\nM563 P0 S\"idex\" X3";
        await using Bench bench = await Bench.StartAsync(Machines.Xyz, idex, "M564 S1 H1", Machines.Xyz.Homed);
        await bench.Host.ExecuteCodeAsync("T0");

        string unhomed = await bench.Host.ExecuteCodeAsync("G1 X10 F6000");
        await bench.Host.ExecuteCodeAsync("M400");
        double uWhileUnhomed = await bench.Host.SettledNumberAsync(model => model.Move.Axes[3].MachinePosition, 0.0);
        await bench.Host.ExecuteCodeAsync("G92 U0");
        string homed = await bench.Host.ExecuteCodeAsync("G1 X10 F6000");
        await bench.Host.ExecuteCodeAsync("M400");
        double u = await bench.Host.SettledNumberAsync(model => model.Move.Axes[3].MachinePosition, 10.0);
        double x = await bench.Host.SettledNumberAsync(model => model.Move.Axes[0].MachinePosition, 0.0);

        Assert.Multiple(() =>
        {
            Assert.That(unhomed, Reply.IsError(CodeErrors.InsufficientAxesHomed));
            Assert.That(uWhileUnhomed, Is.EqualTo(0.0).Within(1e-3), "U did not move");
            Assert.That(homed, Reply.IsEmpty);
            Assert.That(u, Is.EqualTo(10.0).Within(1e-3), "the tool's X is U");
            Assert.That(x, Is.EqualTo(0.0).Within(1e-3), "X did not move");
        });
    }

    /// <summary>With M564 H1, a move that only extrudes runs before homing, while one that also names an axis is refused</summary>
    /// <remarks>
    /// RRF truth: DoStraightMove (GCodes.cpp) checks homing only on the axes moving, and an extruder is not one. Seen on the
    /// emulation bench with nothing homed: G1 E5 extrudes 5 mm, and G1 X5 E1 is "insufficient axes homed"
    /// </remarks>
    [Test]
    public async Task WithH1AnExtruderOnlyMoveRunsBeforeHoming()
    {
        await using Bench bench = await Bench.StartAsync(Machines.Xyze, Machines.OneTool, "M83", "M564 S1 H1");

        int before = bench.CanMaster.ScheduledMoves().Count;
        string extrude = await bench.Host.ExecuteCodeAsync("G1 E5 F300");
        await bench.Host.ExecuteCodeAsync("M400");
        float extruded = bench.CanMaster.ScheduledMoves().Skip(before).Extrusion(Machines.EDriver);
        string withAxis = await bench.Host.ExecuteCodeAsync("G1 X5 E1");

        Assert.Multiple(() =>
        {
            Assert.That(extrude, Reply.IsEmpty);
            Assert.That(extruded, Is.EqualTo(5.0f * Machines.EStepsPerMm).Within(1e-2f), "5 mm extruded");
            Assert.That(withAxis, Reply.IsError(CodeErrors.InsufficientAxesHomed));
        });
    }

    /// <summary>With M564 S1, an arc whose end is past an axis limit is refused, and nothing moves</summary>
    /// <remarks>
    /// RRF truth: DoArcMove (GCodes.cpp) limits the arc's end with LimitPosition and throws TargetUnreachableText when it is
    /// out of reach. Seen on the emulation bench with X limited to 0..200: from X100 Y100, G2 X300 Y100 I100 J0 is
    /// "G2: target position outside machine limits", and the head stays at X100 Y100
    /// </remarks>
    [Test]
    [Category("KnownGap")]
    public async Task WithS1AnArcEndingPastALimitIsRefused()
    {
        await using Bench bench = await StartAsync("M564 S1");
        await bench.Host.ExecuteCodeAsync("G1 X100 Y100 F6000");

        string reply = await bench.Host.ExecuteCodeAsync("G2 X300 Y100 I100 J0");
        (double x, double y) = await PositionAsync(bench, 100.0, 100.0);

        Assert.Multiple(() =>
        {
            Assert.That(reply, Reply.IsError(CodeErrors.TargetUnreachable));
            Assert.That(x, Is.EqualTo(100.0).Within(1e-3), "X did not move");
            Assert.That(y, Is.EqualTo(100.0).Within(1e-3), "Y did not move");
        });
    }

    /// <summary>With M564 S1, an arc that passes an axis limit on its way is refused</summary>
    /// <remarks>
    /// RRF truth: the segmented move code (GCodes.cpp) limits each segment of an arc, and abandons the arc at the first one out
    /// of reach. Seen on the emulation bench with X limited to 0..200: from X100 Y100, the full circle G2 X100 Y100 I-60 J0,
    /// which reaches X-20, is "G2: intermediate position outside machine limits". RepRapFirmware has run the segments before
    /// that one by then; where the head is left on this error path is not asserted
    /// </remarks>
    [Test]
    [Category("KnownGap")]
    public async Task WithS1AnArcPassingALimitIsRefused()
    {
        await using Bench bench = await StartAsync("M564 S1");
        await bench.Host.ExecuteCodeAsync("G1 X100 Y100 F6000");

        Assert.That(await bench.Host.ExecuteCodeAsync("G2 X100 Y100 I-60 J0"), Reply.IsError());
    }

    /// <summary>With M564 H1, an arc is refused while an axis it moves is not homed</summary>
    /// <remarks>
    /// RRF truth: DoArcMove (GCodes.cpp) calls CheckEnoughAxesHomed on the axes it moves, with the tool's maps, and throws
    /// "insufficient axes homed". Seen on the emulation bench with nothing homed: G2 X10 Y0 I5 J0 is "G2: insufficient axes
    /// homed", and the head stays at X0 Y0
    /// </remarks>
    [Test]
    [Category("KnownGap")]
    public async Task WithH1AnArcIsRefusedWhileAnAxisIsUnhomed()
    {
        await using Bench bench = await StartAsync("M564 S1 H1", homed: false);

        string reply = await bench.Host.ExecuteCodeAsync("G2 X10 Y0 I5 J0 F6000");
        (double x, double y) = await PositionAsync(bench, 0.0, 0.0);

        Assert.Multiple(() =>
        {
            Assert.That(reply, Reply.IsError(CodeErrors.InsufficientAxesHomed));
            Assert.That(x, Is.EqualTo(0.0).Within(1e-3), "X did not move");
            Assert.That(y, Is.EqualTo(0.0).Within(1e-3), "Y did not move");
        });
    }

    /// <summary>With M564 S0, an arc goes past the axis limits</summary>
    /// <remarks>
    /// RRF truth: the Cartesian LimitPosition (Kinematics.cpp) applies the M208 limits only when told to. Seen on the
    /// emulation bench: from X100 Y100, G2 X300 Y100 I100 J0 ends at X300 Y100
    /// </remarks>
    [Test]
    [Category("KnownGap")]
    public async Task WithS0AnArcGoesPastTheLimits()
    {
        await using Bench bench = await StartAsync("M564 S0");
        await bench.Host.ExecuteCodeAsync("G1 X100 Y100 F6000");

        string reply = await bench.Host.ExecuteCodeAsync("G2 X300 Y100 I100 J0");
        (double x, double y) = await PositionAsync(bench, 300.0, 100.0);

        Assert.Multiple(() =>
        {
            Assert.That(reply, Reply.IsEmpty);
            Assert.That(x, Is.EqualTo(300.0).Within(1e-3));
            Assert.That(y, Is.EqualTo(100.0).Within(1e-3));
        });
    }

    /// <summary>With M564 S0, a SCARA still refuses a target its arms cannot reach</summary>
    /// <remarks>
    /// RRF truth: ScaraKinematics::LimitPosition keeps a target within the arms' reach whether or not the M208 limits are
    /// applied; S0 lifts only those. Seen on the emulation bench with the SCARA of the kinematics scenarios, homed by
    /// G92 X300 Y0, moves to X100 Y0 and X10 Y0 run under S1, and then under S0 G1 X700 Y0, far beyond the arms' reach, is
    /// "target position outside machine limits"
    /// </remarks>
    [Test]
    [Category("KnownGap")]
    public async Task WithS0AScaraStillRefusesATargetOutOfReach()
    {
        await using Bench bench = await Bench.StartAsync(Machines.Xyz, "M669 K4 P300 D250 A-90:90 B-135:135 C0:0:0 S100 X300 Y0", "M564 S0 H0");
        await bench.Host.ExecuteCodeAsync("G92 X300 Y0 Z0");

        Assert.That(await bench.Host.ExecuteCodeAsync("G1 X700 Y0 F6000"), Reply.IsError(CodeErrors.TargetUnreachable));
    }
}
