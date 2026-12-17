using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using DuetAPI;
using DuetAPI.ObjectModel;
using NUnit.Framework;
using static System.FormattableString;

namespace SystemTests.Scenarios.Codes.Motion;

/// <summary>M290, babystepping</summary>
[TestFixture]
[GCode("M290")]
public class M290Tests : BenchFixture
{
    /// <summary>
    /// M290 babysteps an axis: S is a synonym for Z, amounts accumulate in relative mode, R0
    /// makes the value absolute, and the report prints the offsets
    /// </summary>
    /// <remarks>
    /// RRF GCodes2.cpp case 290 treats S as Z ("S is a synonym for Z"), adds relative amounts to
    /// currentBabyStepOffsets, replaces them when R0 is given, and reports
    /// "Baby stepping offsets (mm):" with each axis; Move.cpp reports GetTotalBabyStepOffset as
    /// move.axes[].babystep
    /// </remarks>
    [Test]
    public async Task M290BabystepsAxes()
    {
        // Homed, as babystepping an axis needs
        await using Bench bench = await Bench.StartAsync(Machines.Xyz, Machines.Xyz.Homed);
        DcsTestHost host = bench.Host;

        Assert.That(await host.ReadModelAsync(model => model.Move.Axes[2].Babystep), Is.EqualTo(0.0).Within(1e-4),
                    "the initial move.axes[2].babystep is 0 (RRF Move.cpp babystep)");

        await host.ExecuteCodeAsync("M290 S0.05");
        Assert.That(await host.ReadModelAsync(model => model.Move.Axes[2].Babystep), Is.EqualTo(0.05).Within(1e-4),
                    "M290 S babysteps Z, S being a synonym for Z (RRF GCodes2.cpp case 290)");

        await host.ExecuteCodeAsync("M290 S0.02");
        Assert.That(await host.ReadModelAsync(model => model.Move.Axes[2].Babystep), Is.EqualTo(0.07).Within(1e-4),
                    "relative M290 amounts accumulate in move.axes[2].babystep (RRF GCodes2.cpp case 290)");

        await host.ExecuteCodeAsync("M290 X0.1");
        Assert.That(await host.ReadModelAsync(model => model.Move.Axes[0].Babystep), Is.EqualTo(0.1).Within(1e-4),
                    "M290 X babysteps the X axis into move.axes[0].babystep (RRF GCodes2.cpp case 290)");

        await host.ExecuteCodeAsync("M290 R0 S0.01");
        Assert.That(await host.ReadModelAsync(model => model.Move.Axes[2].Babystep), Is.EqualTo(0.01).Within(1e-4),
                    "M290 R0 sets move.axes[2].babystep absolutely (RRF GCodes2.cpp case 290)");

        string report = await host.ExecuteCodeAsync("M290");
        Assert.Multiple(() =>
        {
            Assert.That(report, Reply.IsSuccess("Baby stepping offsets (mm)"),
                        "M290 without parameters reports the offsets (RRF GCodes2.cpp case 290)");
            Assert.That(report, Reply.IsSuccess("Z:0.010"),
                        "the M290 report is consistent with move.axes[2].babystep (RRF GCodes2.cpp case 290)");
        });
    }

    /// <summary>The report lists every visible axis, an axis beyond X, Y and Z included</summary>
    /// <remarks>
    /// RRF truth: case 290 walks every visible axis, both to take its letter and to report it. Regression:
    /// m290-baby-step-extra-axis, where M290 U0.4 is reported as "X:0.000 Y:0.000 Z:0.000 U:0.400"
    /// </remarks>
    [Test]
    public async Task M290BabystepsAnExtraAxis()
    {
        string uAxis = Invariant($"M584 U{Expansion.Driver(Machines.DriverBoard, Machines.ADriver)}\nM92 U{Machines.XyStepsPerMm}");
        await using Bench bench = await Bench.StartAsync(Machines.Xyz, uAxis, Machines.Xyz.Homed);

        Assert.That(await bench.Host.ExecuteCodeAsync("M290 U0.4"), Reply.IsEmpty);
        Assert.Multiple(async () =>
        {
            Assert.That(await bench.Host.ReadModelAsync(model => model.Move.Axes[3].Babystep), Is.EqualTo(0.4).Within(1e-4));
            Assert.That(await bench.Host.ExecuteCodeAsync("M290"),
                        Reply.IsSuccess("Baby stepping offsets (mm): X:0.000 Y:0.000 Z:0.000 U:0.400"));
        });
    }

    /// <summary>With both Z and S given, Z is used</summary>
    /// <remarks>
    /// RRF truth: case 290 tests Seen('Z') before Seen('S'), so S is read only when Z is absent. Seen on the emulation
    /// bench: after M290 R0 Z0.2 S0.5 the report shows Z:0.200
    /// </remarks>
    [Test]
    public async Task WithZAndSZIsUsed()
    {
        await using Bench bench = await Bench.StartAsync(Machines.Xyz, Machines.Xyz.Homed);

        await bench.Host.ExecuteCodeAsync("M290 R0 Z0.2 S0.5");

        Assert.That(await bench.Host.ReadModelAsync(model => model.Move.Axes[2].Babystep), Is.EqualTo(0.2).Within(1e-4));
    }

    /// <summary>Only R0 makes the amounts absolute: R1 and any other R add to the offsets</summary>
    /// <remarks>
    /// RRF truth: absolute is <c>gb.Seen('R') &amp;&amp; gb.GetIValue() == 0</c>. Seen on the emulation bench: from Z:0.200,
    /// M290 R1 S0.1 and M290 R2 S0.1 leave Z:0.400
    /// </remarks>
    [Test]
    public async Task OnlyR0MakesTheAmountsAbsolute()
    {
        await using Bench bench = await Bench.StartAsync(Machines.Xyz, Machines.Xyz.Homed);
        await bench.Host.ExecuteCodeAsync("M290 R0 S0.2");

        await bench.Host.ExecuteCodeAsync("M290 R1 S0.1");
        await bench.Host.ExecuteCodeAsync("M290 R2 S0.1");

        Assert.That(await bench.Host.ReadModelAsync(model => model.Move.Axes[2].Babystep), Is.EqualTo(0.4).Within(1e-4));
    }

    /// <summary>An amount can be an expression</summary>
    /// <remarks>Seen on the emulation bench: M290 R0 S{0.05*2} leaves Z:0.100</remarks>
    [Test]
    public async Task AnAmountCanBeAnExpression()
    {
        await using Bench bench = await Bench.StartAsync(Machines.Xyz, Machines.Xyz.Homed);

        Assert.That(await bench.Host.ExecuteCodeAsync("M290 R0 S{0.05*2}"), Reply.IsEmpty);
        Assert.That(await bench.Host.ReadModelAsync(model => model.Move.Axes[2].Babystep), Is.EqualTo(0.1).Within(1e-4));
    }

    /// <summary>The report gives each offset to three decimals</summary>
    /// <remarks>RRF truth: the report prints each axis with %.3f. Seen on the emulation bench: 0.1 plus S0.12345 reads 0.223</remarks>
    [Test]
    public async Task TheReportGivesThreeDecimals()
    {
        await using Bench bench = await Bench.StartAsync(Machines.Xyz, Machines.Xyz.Homed);
        await bench.Host.ExecuteCodeAsync("M290 R0 S0.1");
        await bench.Host.ExecuteCodeAsync("M290 S0.12345");

        Assert.That(await bench.Host.ExecuteCodeAsync("M290"), Reply.IsSuccess(" Z:0.223"));
    }

    /// <summary>A relative amount is limited to 10 mm a command; an absolute one is not</summary>
    /// <remarks>
    /// RRF truth: relative amounts are constrained to ±MaxRelativeBabystepping, which is 10 mm (Configuration.h, raised from
    /// 1 mm for an OEM printing 40 mm layers); R0 amounts are not constrained. Seen on the emulation bench: M290 S15 leaves
    /// Z:10.000, and M290 R0 S15 leaves Z:15.000
    /// </remarks>
    [Test]
    [Category("KnownGap")]
    public async Task ARelativeAmountIsLimitedTo10Mm()
    {
        await using Bench bench = await Bench.StartAsync(Machines.Xyz, Machines.Xyz.Homed);

        await bench.Host.ExecuteCodeAsync("M290 S15");
        double? relative = await bench.Host.ReadModelAsync(model => model.Move.Axes[2].Babystep);
        await bench.Host.ExecuteCodeAsync("M290 R0 S15");
        double? absolute = await bench.Host.ReadModelAsync(model => model.Move.Axes[2].Babystep);

        Assert.Multiple(() =>
        {
            Assert.That(relative, Is.EqualTo(10.0).Within(1e-4), "a relative step of 15 mm is cut to 10 mm");
            Assert.That(absolute, Is.EqualTo(15.0).Within(1e-4), "an absolute offset of 15 mm is taken as it is");
        });
    }

    /// <summary>When an unhomed axis must be homed before it moves, a relative babystep on it is refused and an absolute one is taken without moving</summary>
    /// <remarks>
    /// RRF truth: case 290 runs CheckEnoughAxesHomed on the axes mentioned. If any must be homed first, a relative amount is
    /// refused ("insufficient axes homed"), while an absolute one still sets the offset; nothing moves, because only homed
    /// axes are babystepped. Seen on the emulation bench without homing (M564 H1): M290 S0.1 is "insufficient axes homed",
    /// and M290 R0 S0.1 sets Z:0.100 with the machine position still 0
    /// </remarks>
    [Test]
    [Category("KnownGap")]
    public async Task WhenAxesMustBeHomedAnUnhomedAxisTakesOnlyAnAbsoluteAmount()
    {
        await using Bench bench = await Bench.StartAsync(Machines.Xyz, "M564 H1");

        string relative = await bench.Host.ExecuteCodeAsync("M290 S0.1");
        double? afterRelative = await bench.Host.ReadModelAsync(model => model.Move.Axes[2].Babystep);
        string absolute = await bench.Host.ExecuteCodeAsync("M290 R0 S0.1");
        await bench.Host.ExecuteCodeAsync("M400");

        Assert.Multiple(async () =>
        {
            Assert.That(relative, Reply.IsError(), "a relative babystep of an unhomed axis is refused");
            Assert.That(afterRelative, Is.EqualTo(0.0).Within(1e-4), "and changes nothing");
            Assert.That(absolute, Reply.IsEmpty);
            Assert.That(await bench.Host.ReadModelAsync(model => model.Move.Axes[2].Babystep), Is.EqualTo(0.1).Within(1e-4));
            Assert.That(bench.CanMaster.ScheduledSteps(Machines.ZDriver), Is.Zero, "the unhomed axis did not move");
        });
    }

    /// <summary>When axes may move unhomed, an unhomed axis takes a relative babystep but does not move until the next move</summary>
    /// <remarks>
    /// RRF truth: with M564 H0, CheckEnoughAxesHomed finds nothing that must be homed, so the amount is taken, but only
    /// homed axes are moved at once (IsAxisHomed). The offset then applies to the next move. Seen on the emulation bench
    /// with M564 H0 and no homing: after M290 S0.1, Z is still at 0; after G1 Z5 the user position is 5.000 and the
    /// machine position 5.100
    /// </remarks>
    [Test]
    public async Task AnUnhomedAxisMovesItsBabystepWithTheNextMove()
    {
        await using Bench bench = await Bench.StartAsync(Machines.Xyz);

        Assert.That(await bench.Host.ExecuteCodeAsync("M290 S0.1"), Reply.IsEmpty);
        await bench.Host.ExecuteCodeAsync("M400");
        int stepsAfterBabystep = bench.CanMaster.ScheduledSteps(Machines.ZDriver);
        await bench.Host.ExecuteCodeAsync("G90");
        await bench.Host.ExecuteCodeAsync("G1 Z5 F600");
        await bench.Host.ExecuteCodeAsync("M400");

        Assert.Multiple(() =>
        {
            Assert.That(stepsAfterBabystep, Is.Zero, "the unhomed Z did not move for the babystep");
            Assert.That(bench.CanMaster.ScheduledSteps(Machines.ZDriver), Is.EqualTo(5.1 * Machines.ZStepsPerMm).Within(1),
                        "the next move took Z to 5.1");
        });
    }

    /// <summary>With nothing moving, a babystep of a homed axis moves it at once, leaving the user position where it was</summary>
    /// <remarks>
    /// RRF truth: when the babystep could not be pushed into queued moves and nothing is moving, case 290 makes a
    /// single-segment move of the amount (NewSingleSegmentMoveAvailable). Seen on the emulation bench: after M290 S0.1 and
    /// M400, Z's user position is 0.00 and its machine position 0.100
    /// </remarks>
    [Test]
    [Category("KnownGap")]
    public async Task WithNothingMovingABabystepMovesTheAxisAtOnce()
    {
        await using Bench bench = await Bench.StartAsync(Machines.Xyz, Machines.Xyz.Homed);

        Assert.That(await bench.Host.ExecuteCodeAsync("M290 S0.1"), Reply.IsEmpty);
        await bench.Host.ExecuteCodeAsync("M400");

        Assert.Multiple(async () =>
        {
            Assert.That(bench.CanMaster.ScheduledSteps(Machines.ZDriver), Is.EqualTo(0.1 * Machines.ZStepsPerMm).Within(1),
                        "Z moved 0.1 mm");
            Assert.That(await bench.Host.ReadModelAsync(model => model.Move.Axes[2].UserPosition), Is.EqualTo(0.0).Within(1e-3),
                        "the user position did not change");
        });
    }

    /// <summary>After a babystep, a move goes to its target plus the offset, and the user position is the target</summary>
    /// <remarks>
    /// RRF truth: the offset is added between user and machine coordinates (GCodes::ToolOffsetTransform,
    /// currentBabyStepOffsets). Seen on the emulation bench: after M290 S0.1 and G1 Z5, the user position is 5.000, the
    /// machine position 5.100, and M114 gives Z:5.000 with Count 2040 for Z
    /// </remarks>
    [Test]
    public async Task AfterABabystepAMoveGoesToTheTargetPlusTheOffset()
    {
        await using Bench bench = await Bench.StartAsync(Machines.Xyz, Machines.Xyz.Homed);
        await bench.Host.ExecuteCodeAsync("M290 S0.1");
        await bench.Host.ExecuteCodeAsync("M400");

        await bench.Host.ExecuteCodeAsync("G90");
        await bench.Host.ExecuteCodeAsync("G1 Z5 F600");
        await bench.Host.ExecuteCodeAsync("M400");

        Assert.Multiple(async () =>
        {
            Assert.That(bench.CanMaster.ScheduledSteps(Machines.ZDriver), Is.EqualTo(5.1 * Machines.ZStepsPerMm).Within(1),
                        "Z ends at 5.1");
            Assert.That(await bench.Host.ReadModelAsync(model => model.Move.Axes[2].UserPosition), Is.EqualTo(5.0).Within(1e-3));
            Assert.That(await bench.Host.ExecuteCodeAsync("M114"), Does.StartWith("X:0.000 Y:0.000 Z:5.000 "));
        });
    }

    /// <summary>M290 sent straight after a move never loses that move, however soon it follows</summary>
    /// <remarks>
    /// RRF truth: case 290 only changes the offsets and pushes the babystep into the queued moves; it never discards a
    /// move. A move command followed at once by M290 has to run in full, every time. The race this guards against is
    /// timing-dependent, so the pair is sent several times on one bench, with no pause between the two codes, and every
    /// move is checked
    /// </remarks>
    [Test]
    public async Task M290StraightAfterAMoveNeverLosesIt()
    {
        const int moves = 8;
        const float stepMm = 5.0f;
        await using Bench bench = await Bench.StartAsync(Machines.Xyz, Machines.Xyz.Homed);
        await bench.Host.ExecuteCodeAsync("G91");

        for (int i = 0; i < moves; i++)
        {
            await bench.Host.ExecuteCodeAsync(Invariant($"G1 X{stepMm} F6000"));
            await bench.Host.ExecuteCodeAsync("M290 S0.01");
        }
        await bench.Host.ExecuteCodeAsync("M400");

        Assert.Multiple(async () =>
        {
            Assert.That(bench.CanMaster.ScheduledSteps(Machines.XDriver), Is.EqualTo(moves * stepMm * Machines.XyStepsPerMm),
                        "every X move was sent");
            Assert.That(await bench.Host.SettledNumberAsync(model => model.Move.Axes[0].MachinePosition, moves * stepMm),
                        Is.EqualTo(moves * stepMm).Within(1e-3), "and the machine is where they took it");
        });
    }

    /// <summary>A babystep sent while a move runs does not disturb that move, and the next move takes up the offset</summary>
    /// <remarks>
    /// RRF truth: case 290 pushes what it can into the queued moves (Move::PushBabyStepping) and adds the rest to the
    /// position the next move starts from, without stopping the move in progress. Seen on the emulation bench: M290 S0.1
    /// sent while G1 X100 F600 runs answers at once, X ends at 100.000, and the following G1 Z5 ends with Z's machine
    /// position at 5.100. Likewise M290 X0.5 during that move leaves X at 100.000, and a following G1 X110 ends at 110.500
    /// </remarks>
    [Test]
    [Category("LongRunning")]
    public async Task ABabystepDuringAMoveDoesNotDisturbIt()
    {
        using SteppedTimeline timeline = new();
        await using Bench bench = await Bench.With(Machines.Xyz, Machines.Xyz.Homed).SteppedBy(timeline).StartAsync();
        await timeline.WhileRunningAsync(() => bench.Host.ExecuteCodeAsync("G90"));
        await bench.Host.ExecuteCodeAsync("G1 X100 F600");

        Task<string> babystep = bench.Host.ExecuteCodeAsync("M290 S0.1");
        await Task.Delay(StandstillWaits.Settle);
        bool answeredWhileMoving = babystep.IsCompleted;
        string reply = await timeline.WhileRunningAsync(() => babystep);
        await timeline.WhileRunningAsync(() => bench.Host.ExecuteCodeAsync("M400"));
        int xSteps = bench.CanMaster.ScheduledSteps(Machines.XDriver);
        await timeline.WhileRunningAsync(() => bench.Host.ExecuteCodeAsync("G1 Z5 F600"));
        await timeline.WhileRunningAsync(() => bench.Host.ExecuteCodeAsync("M400"));

        Assert.Multiple(() =>
        {
            Assert.That(answeredWhileMoving, Is.True, "M290 did not wait for the move");
            Assert.That(reply, Reply.IsEmpty);
            Assert.That(xSteps, Is.EqualTo(100 * Machines.XyStepsPerMm), "the X move went to 100 as commanded");
            Assert.That(bench.CanMaster.ScheduledSteps(Machines.ZDriver), Is.EqualTo(5.1 * Machines.ZStepsPerMm).Within(1),
                        "the next move took up the offset");
        });
    }

    /// <summary>X and Y take babysteps as Z does, each in its own offset</summary>
    /// <remarks>
    /// RRF truth: case 290 handles every axis letter the same way, through that axis's slot of currentBabyStepOffsets.
    /// Regression: m290-baby-step-xy, where after M290 X0.05 Y-0.05 and M290 R0 X0.2 Y0.2 the report is
    /// "X:0.200 Y:0.200 Z:0.000"
    /// </remarks>
    [Test]
    public async Task XAndYTakeBabystepsAsZDoes()
    {
        await using Bench bench = await Bench.StartAsync(Machines.Xyz, Machines.Xyz.Homed);

        await bench.Host.ExecuteCodeAsync("M290 X0.05 Y-0.05");
        double x = await bench.Host.ReadModelAsync(model => model.Move.Axes[0].Babystep);
        double y = await bench.Host.ReadModelAsync(model => model.Move.Axes[1].Babystep);
        await bench.Host.ExecuteCodeAsync("M290 R0 X0.2 Y0.2");

        Assert.Multiple(async () =>
        {
            Assert.That(x, Is.EqualTo(0.05).Within(1e-4));
            Assert.That(y, Is.EqualTo(-0.05).Within(1e-4));
            Assert.That(await bench.Host.ExecuteCodeAsync("M290"), Reply.IsSuccess("Baby stepping offsets (mm): X:0.200 Y:0.200 Z:0.000"));
        });
    }

    /// <summary>A negative relative amount is limited to -10 mm</summary>
    /// <remarks>
    /// RRF truth: relative amounts are constrained to ±MaxRelativeBabystepping (10 mm). Seen on the emulation bench: M290
    /// S-15 leaves Z:-10.000
    /// </remarks>
    [Test]
    [Category("KnownGap")]
    public async Task ANegativeRelativeAmountIsLimitedTo10Mm()
    {
        await using Bench bench = await Bench.StartAsync(Machines.Xyz, Machines.Xyz.Homed);

        await bench.Host.ExecuteCodeAsync("M290 S-15");

        Assert.That(await bench.Host.ReadModelAsync(model => model.Move.Axes[2].Babystep), Is.EqualTo(-10.0).Within(1e-4));
    }

    /// <summary>The object model gives the offset to three decimals</summary>
    /// <remarks>
    /// RRF truth: move.axes[].babystep is published with three decimal places (Move.cpp, OBJECT_MODEL_FUNC_NOSELF(..., 3)).
    /// Seen on the emulation bench: after M290 S0.12345, move.axes[2].babystep is 0.123
    /// </remarks>
    [Test]
    [Category("KnownGap")]
    public async Task TheObjectModelGivesThreeDecimals()
    {
        await using Bench bench = await Bench.StartAsync(Machines.Xyz, Machines.Xyz.Homed);

        await bench.Host.ExecuteCodeAsync("M290 S0.12345");

        Assert.That(await bench.Host.ReadModelAsync(model => model.Move.Axes[2].Babystep), Is.EqualTo(0.123).Within(1e-6));
    }

    /// <summary>An absolute babystep of a homed axis moves it by the change in offset</summary>
    /// <remarks>
    /// RRF truth: with R0 the amount moved is the new offset less the old (differences[axis] = fval - offset), moved at once
    /// when nothing else is moving. Seen on the emulation bench: M290 R0 S0.2 takes Z's machine position to 0.200, and
    /// M290 R0 S0 brings it back to 0, the user position staying 0 throughout
    /// </remarks>
    [Test]
    [Category("KnownGap")]
    public async Task AnAbsoluteBabystepMovesByTheChangeInOffset()
    {
        await using Bench bench = await Bench.StartAsync(Machines.Xyz, Machines.Xyz.Homed);

        await bench.Host.ExecuteCodeAsync("M290 R0 S0.2");
        await bench.Host.ExecuteCodeAsync("M400");
        int up = bench.CanMaster.ScheduledSteps(Machines.ZDriver);
        await bench.Host.ExecuteCodeAsync("M290 R0 S0");
        await bench.Host.ExecuteCodeAsync("M400");

        Assert.Multiple(async () =>
        {
            Assert.That(up, Is.EqualTo(0.2 * Machines.ZStepsPerMm).Within(1), "R0 S0.2 moved Z up 0.2 mm");
            Assert.That(bench.CanMaster.ScheduledSteps(Machines.ZDriver), Is.Zero.Within(1), "R0 S0 moved it back");
            Assert.That(await bench.Host.ReadModelAsync(model => model.Move.Axes[2].UserPosition), Is.EqualTo(0.0).Within(1e-3));
        });
    }

    /// <summary>A babystep adds to the tool's offset</summary>
    /// <remarks>
    /// RRF truth: GCodes::ToolOffsetTransform adds currentBabyStepOffsets less the tool's offset. Seen on the emulation bench
    /// with a tool offset of Z-2: G1 Z10 puts Z's machine position at 12.000; after M290 S0.3, G1 Z12 puts it at 14.300 with
    /// the user position at 12.000, and M114 gives Count 5720 for Z
    /// </remarks>
    [Test]
    public async Task ABabystepAddsToTheToolOffset()
    {
        await using Bench bench = await Bench.StartAsync(Machines.Xyze, Machines.OneTool, "G10 P0 Z-2", Machines.Xyze.Homed);
        await bench.Host.ExecuteCodeAsync("G90");
        await bench.Host.ExecuteCodeAsync("G1 Z10 F600");
        await bench.Host.ExecuteCodeAsync("M400");
        await bench.Host.ExecuteCodeAsync("M290 S0.3");
        await bench.Host.ExecuteCodeAsync("M400");

        await bench.Host.ExecuteCodeAsync("G1 Z12 F600");
        await bench.Host.ExecuteCodeAsync("M400");

        Assert.Multiple(async () =>
        {
            // The machine position rather than the steps sent: the homing G92 runs with the tool already selected, so Z
            // starts at a machine position of 2, not 0
            Assert.That(await bench.Host.SettledNumberAsync(model => model.Move.Axes[2].MachinePosition, 14.3), Is.EqualTo(14.3).Within(1e-3),
                        "Z ends at 12 plus the 2 mm tool offset plus the 0.3 mm babystep");
            Assert.That(await bench.Host.ReadModelAsync(model => model.Move.Axes[2].UserPosition), Is.EqualTo(12.0).Within(1e-3));
        });
    }

    /// <summary>Homing keeps the babystep offset</summary>
    /// <remarks>
    /// RRF truth: currentBabyStepOffsets is cleared only when GCodes is initialised; homing does not touch it. Seen on the
    /// emulation bench with homez.g doing G92 Z0: after M290 R0 S0.2 and G28 Z the offset is still 0.200 and the machine
    /// position 0.200; G1 Z5 then ends with the machine position at 5.200
    /// </remarks>
    [Test]
    public async Task HomingKeepsTheOffset()
    {
        await using Bench bench = await Bench.With(Machines.Xyz, Machines.Xyz.Homed)
                                             .WithSd(sd => sd.WriteSys("homez.g", "G92 Z0\n"))
                                             .StartAsync();
        await bench.Host.ExecuteCodeAsync("M290 R0 S0.2");
        await bench.Host.ExecuteCodeAsync("M400");

        string homing = await bench.Host.ExecuteCodeAsync("G28 Z");
        double afterHoming = await bench.Host.ReadModelAsync(model => model.Move.Axes[2].Babystep);
        await bench.Host.ExecuteCodeAsync("G90");
        await bench.Host.ExecuteCodeAsync("G1 Z5 F600");
        await bench.Host.ExecuteCodeAsync("M400");

        Assert.Multiple(async () =>
        {
            Assert.That(homing, Reply.IsEmpty);
            Assert.That(afterHoming, Is.EqualTo(0.2).Within(1e-4), "G28 left the offset alone");
            Assert.That(await bench.Host.SettledNumberAsync(model => model.Move.Axes[2].MachinePosition, 5.2), Is.EqualTo(5.2).Within(1e-3),
                        "and the next move still carries it");
        });
    }

    /// <summary>On a delta, a Z babystep moves every tower</summary>
    /// <remarks>
    /// RRF truth: the babystep is a Cartesian Z offset, so the immediate babystep move goes through the delta kinematics and
    /// turns all three towers. Seen on the emulation bench with M665 L300 R150 B120 H350 at X80 Y80 Z400 steps/mm, homed by
    /// G92 X0 Y0 Z100: M290 S0.5 adds 40, 40 and 200 steps to the three towers' counts, and the machine Z becomes 100.503
    /// </remarks>
    [Test]
    [Category("KnownGap")]
    public async Task OnADeltaAZBabystepMovesEveryTower()
    {
        await using Bench bench = await Bench.StartAsync(Machines.Xyz, "M665 L300 R150 B120 H350", "G92 X0 Y0 Z100");

        Assert.That(await bench.Host.ExecuteCodeAsync("M290 S0.5"), Reply.IsEmpty);
        await bench.Host.ExecuteCodeAsync("M400");

        Assert.Multiple(() =>
        {
            Assert.That(bench.CanMaster.ScheduledSteps(Machines.XDriver), Is.EqualTo(0.5 * Machines.XyStepsPerMm).Within(1), "tower X");
            Assert.That(bench.CanMaster.ScheduledSteps(Machines.YDriver), Is.EqualTo(0.5 * Machines.XyStepsPerMm).Within(1), "tower Y");
            Assert.That(bench.CanMaster.ScheduledSteps(Machines.ZDriver), Is.EqualTo(0.5 * Machines.ZStepsPerMm).Within(1), "tower Z");
        });
    }

    /// <summary>A rotary axis takes a babystep in degrees and moves at once</summary>
    /// <remarks>
    /// RRF truth: case 290 takes any visible axis, and the immediate babystep move marks rotary axes as such
    /// (rotationalAxesMentioned). Seen on the emulation bench with A rotary at 10 steps/degree: M290 A5 leaves A's offset
    /// at 5.000, its user position at 0 and its machine position at 5.000, and M114 gives Count 50 for A. The scenario uses
    /// half a degree, so that no limit on a relative amount affects it
    /// </remarks>
    [Test]
    [Category("KnownGap")]
    public async Task ARotaryAxisTakesABabystep()
    {
        await using Bench bench = await Bench.StartAsync(Machines.Xyz, Machines.RotaryA, Machines.Xyz.Homed, "G92 A0");

        Assert.That(await bench.Host.ExecuteCodeAsync("M290 A0.5"), Reply.IsEmpty);
        await bench.Host.ExecuteCodeAsync("M400");

        Assert.Multiple(async () =>
        {
            Assert.That(await bench.Host.ReadModelAsync(model => model.Move.Axes[3].Babystep), Is.EqualTo(0.5).Within(1e-4));
            Assert.That(bench.CanMaster.ScheduledSteps(Machines.ADriver), Is.EqualTo(0.5 * Machines.AStepsPerDegree).Within(1),
                        "A turned half a degree");
            Assert.That(await bench.Host.ReadModelAsync(model => model.Move.Axes[3].UserPosition), Is.EqualTo(0.0).Within(1e-3));
        });
    }

    /// <summary>R without an axis reports the offsets, as M290 alone does</summary>
    /// <remarks>
    /// RRF truth: case 290 reports whenever no axis was mentioned, whatever R says. Seen on the emulation bench: M290 R0 and
    /// M290 R1 each answer "Baby stepping offsets (mm): X:0.000 Y:0.000 Z:0.100" after M290 R0 S0.1
    /// </remarks>
    [TestCase("M290 R0")]
    [TestCase("M290 R1")]
    public async Task RWithoutAnAxisReports(string code)
    {
        await using Bench bench = await Bench.StartAsync(Machines.Xyz, Machines.Xyz.Homed);
        await bench.Host.ExecuteCodeAsync("M290 R0 S0.1");

        Assert.That(await bench.Host.ExecuteCodeAsync(code), Reply.IsSuccess("Baby stepping offsets (mm): X:0.000 Y:0.000 Z:0.100"));
    }

    /// <summary>An amount that is missing or not a number is refused</summary>
    /// <remarks>
    /// RRF truth: case 290 reads the amount with GetFValue. Seen on the emulation bench: M290 S and M290 S"abc" are both
    /// "expected number after 'S'". Only the refusal is checked: that wording comes from RRF's parser, and DSF may word it
    /// its own way
    /// </remarks>
    [TestCase("M290 S")]
    [TestCase("M290 S\"abc\"")]
    public async Task AnAmountThatIsNotANumberIsRefused(string code)
    {
        await using Bench bench = await Bench.StartAsync(Machines.Xyz, Machines.Xyz.Homed);

        Assert.That(await bench.Host.ExecuteCodeAsync(code), Reply.IsError(), "the amount is refused");
        Assert.That(await bench.Host.ReadModelAsync(model => model.Move.Axes[2].Babystep), Is.EqualTo(0.0).Within(1e-4));
    }

    /// <summary>A hidden axis cannot be babystepped: its letter is ignored, and with no other axis M290 reports</summary>
    /// <remarks>
    /// RRF truth: case 290 walks only the visible axes. Seen on the emulation bench with U hidden by M584 P3: M290 U0.4
    /// answers with the report "Baby stepping offsets (mm): X:0.000 Y:0.000 Z:0.000", and U's offset stays 0
    /// </remarks>
    [Test]
    [Category("KnownGap")]
    public async Task AHiddenAxisCannotBeBabystepped()
    {
        string hiddenU = Invariant($"M584 U{Expansion.Driver(Machines.DriverBoard, Machines.ADriver)} P3\nM92 U{Machines.XyStepsPerMm}");
        await using Bench bench = await Bench.StartAsync(Machines.Xyz, hiddenU, Machines.Xyz.Homed);

        string reply = await bench.Host.ExecuteCodeAsync("M290 U0.4");

        Assert.Multiple(async () =>
        {
            Assert.That(reply, Reply.IsSuccess("Baby stepping offsets (mm): X:0.000 Y:0.000 Z:0.000"));
            Assert.That(await bench.Host.ReadModelAsync(model => model.Move.Axes[3].Babystep), Is.EqualTo(0.0).Within(1e-4));
        });
    }

    /// <summary>The babystep is not scaled by M579: it is added after the scaling</summary>
    /// <remarks>
    /// RRF truth: GCodes::ToolOffsetTransform computes user × scale + babystep. Seen on the emulation bench with M579 X2:
    /// after M290 X0.5, G1 X10 ends with X's user position at 10.000 and machine position at 20.500. This scenario also
    /// needs M579
    /// </remarks>
    [Test]
    [Category("KnownGap")]
    public async Task TheBabystepIsNotScaled()
    {
        await using Bench bench = await Bench.StartAsync(Machines.Xyz, "M579 X2", Machines.Xyz.Homed);
        await bench.Host.ExecuteCodeAsync("M290 X0.5");
        await bench.Host.ExecuteCodeAsync("M400");

        await bench.Host.ExecuteCodeAsync("G90");
        await bench.Host.ExecuteCodeAsync("G1 X10 F6000");
        await bench.Host.ExecuteCodeAsync("M400");

        Assert.Multiple(async () =>
        {
            Assert.That(await bench.Host.SettledNumberAsync(model => model.Move.Axes[0].MachinePosition, 20.5), Is.EqualTo(20.5).Within(1e-3));
            Assert.That(await bench.Host.ReadModelAsync(model => model.Move.Axes[0].UserPosition), Is.EqualTo(10.0).Within(1e-3));
        });
    }

    /// <summary>A G53 move still carries the babystep, and so does a move in an offset workplace</summary>
    /// <remarks>
    /// RRF truth: G53 drops the workplace and tool offsets from the target (GCodes.cpp, g53Active), but the babystep is
    /// added afterwards in ToolOffsetTransform; a workplace offset adds to it. Seen on the emulation bench: after M290 S0.1,
    /// G53 G1 Z5 ends with Z's machine position at 5.100; after G10 L2 P1 Z3 and G54, G1 Z5 ends at 8.100 with the user
    /// position 5.000
    /// </remarks>
    [Test]
    public async Task G53AndWorkplaceMovesCarryTheBabystep()
    {
        await using Bench bench = await Bench.StartAsync(Machines.Xyz, Machines.Xyz.Homed);
        await bench.Host.ExecuteCodeAsync("M290 S0.1");
        await bench.Host.ExecuteCodeAsync("M400");
        await bench.Host.ExecuteCodeAsync("G90");

        await bench.Host.ExecuteCodeAsync("G53 G1 Z5 F600");
        await bench.Host.ExecuteCodeAsync("M400");
        double g53 = await bench.Host.SettledNumberAsync(model => model.Move.Axes[2].MachinePosition, 5.1);
        await bench.Host.ExecuteCodeAsync("G10 L2 P1 Z3");
        await bench.Host.ExecuteCodeAsync("G54");
        await bench.Host.ExecuteCodeAsync("G1 Z5 F600");
        await bench.Host.ExecuteCodeAsync("M400");

        Assert.Multiple(async () =>
        {
            Assert.That(g53, Is.EqualTo(5.1).Within(1e-3), "G53 G1 Z5");
            Assert.That(await bench.Host.SettledNumberAsync(model => model.Move.Axes[2].MachinePosition, 8.1), Is.EqualTo(8.1).Within(1e-3),
                        "G1 Z5 with a workplace Z offset of 3");
            Assert.That(await bench.Host.ReadModelAsync(model => model.Move.Axes[2].UserPosition), Is.EqualTo(5.0).Within(1e-3));
        });
    }

    /// <summary>The move a babystep makes at once runs at the default feed rate, not at the last F given</summary>
    /// <remarks>
    /// RRF truth: case 290 sets the babystep move's feed rate to DefaultFeedRate, 3000 mm/min (Configuration.h), whatever
    /// F the input last used. The emulation bench gives no move speeds, so this rests on the source
    /// </remarks>
    [Test]
    [Category("KnownGap")]
    public async Task TheImmediateMoveRunsAtTheDefaultFeedRate()
    {
        await using Bench bench = await Bench.StartAsync(Machines.Xyz, Machines.Xyz.Homed);
        await bench.Host.ExecuteCodeAsync("G91");
        await bench.Host.ExecuteCodeAsync("G1 Y1 F600");
        await bench.Host.ExecuteCodeAsync("M400");

        await bench.Host.ExecuteCodeAsync("M290 R0 X10");
        await bench.Host.ExecuteCodeAsync("M400");
        ScheduledMove[] babystepMoves = [.. bench.CanMaster.ScheduledMoves().Where(m => m.DriverFor(Machines.DriverBoard, Machines.XDriver) is not null)];

        Assert.That(babystepMoves, Has.Length.EqualTo(1), "one babystep move of X");
        Assert.That(MoveCapture.MmPerSecond(babystepMoves[0].Header.TopSpeed), Is.EqualTo(3000.0f / 60).Within(1e-2f),
                    "at 50 mm/s, not the 10 mm/s of the last F");
    }

    /// <summary>In a job, M290 read while the move before it is still queued changes the offset without losing that move</summary>
    /// <remarks>
    /// RRF truth: M290 is not among the codes held back behind moves (GCodeQueue::ShouldQueueMCode), so in a job it runs
    /// when it is read, pushing the babystep into the moves already queued; the queued move still runs to its target, and
    /// the moves after it carry the offset. The timeline is held while the X move is queued, so M290 is read before it
    /// runs. Running a job on the emulation bench is not possible here, so this rests on the source
    /// </remarks>
    [Test]
    public async Task InAJobM290KeepsTheQueuedMoveAndTheMovesAfterCarryTheOffset()
    {
        using SteppedTimeline timeline = new();
        await using Bench bench = await Bench.With(Machines.Xyz, Machines.Xyz.Homed)
                                             .SteppedBy(timeline)
                                             .WithSd(sd => sd.WriteGCode("job.gcode", "G90\nG1 X20 F600\nM290 S0.1\nG1 Z5 F600\n"))
                                             .StartAsync();

        await timeline.WhileRunningAsync(() => bench.Host.ExecuteCodeAsync("M32 \"0:/gcodes/job.gcode\""));
        await bench.Host.WaitForModelAsync(model => model.Move.Axes[2].Babystep, 0.1f, "M290 to be read with the timeline held");
        await timeline.WhileRunningAsync(() => bench.Host.WaitForStatusAsync(MachineStatus.Idle, 120_000));

        Assert.Multiple(async () =>
        {
            Assert.That(bench.CanMaster.ScheduledSteps(Machines.XDriver), Is.EqualTo(20 * Machines.XyStepsPerMm), "the X move went to 20");
            Assert.That(bench.CanMaster.ScheduledSteps(Machines.ZDriver), Is.EqualTo(5.1 * Machines.ZStepsPerMm).Within(1),
                        "the Z move carries the offset");
            Assert.That(await bench.Host.ReadModelAsync(model => model.Move.Axes[0].UserPosition), Is.EqualTo(20.0).Within(1e-3));
        });
    }

    /// <summary>
    /// A tool that maps X onto another axis uses that axis's babystep, not X's, and a tool that maps X onto two axes gives
    /// each its own
    /// </summary>
    /// <remarks>
    /// RRF truth: ToolOffsetTransform adds, for each machine axis the tool's X map names, that axis's own babystep. Seen on
    /// the emulation bench with U added, tool 0 mapping X to U (M563 P0 D0 X3) and tool 1 mapping X to X and U
    /// (M563 P1 D0 X0:3): after M290 R0 X0.3 U0.5, G1 X10 with T0 ends with U's machine position at 10.500; G1 X20 with
    /// T1 then ends with X at 20.300 and U at 20.500
    /// </remarks>
    [Test]
    public async Task AToolMappingXUsesTheMappedAxesBabysteps()
    {
        const int uAxis = 3;
        string uAxisConfig = Invariant($"M584 U{Expansion.Driver(Machines.DriverBoard, Machines.ADriver)}\nM92 U{Machines.XyStepsPerMm}");
        await using Bench bench = await Bench.StartAsync(Machines.Xyze, uAxisConfig, "M563 P0 D0 X3", "M563 P1 D0 X0:3",
                                                         Machines.Xyze.Homed, "G92 U0");
        await bench.Host.ExecuteCodeAsync("T0");
        await bench.Host.ExecuteCodeAsync("M290 R0 X0.3 U0.5");
        await bench.Host.ExecuteCodeAsync("M400");
        await bench.Host.ExecuteCodeAsync("G90");

        await bench.Host.ExecuteCodeAsync("G1 X10 F6000");
        await bench.Host.ExecuteCodeAsync("M400");
        double uWithT0 = await bench.Host.SettledNumberAsync(model => model.Move.Axes[uAxis].MachinePosition, 10.5);
        await bench.Host.ExecuteCodeAsync("T1");
        await bench.Host.ExecuteCodeAsync("G1 X20 F6000");
        await bench.Host.ExecuteCodeAsync("M400");

        Assert.Multiple(async () =>
        {
            Assert.That(uWithT0, Is.EqualTo(10.5).Within(1e-3), "T0 drives U with U's babystep");
            Assert.That(await bench.Host.SettledNumberAsync(model => model.Move.Axes[0].MachinePosition, 20.3), Is.EqualTo(20.3).Within(1e-3),
                        "T1 drives X with X's babystep");
            Assert.That(await bench.Host.SettledNumberAsync(model => model.Move.Axes[uAxis].MachinePosition, 20.5), Is.EqualTo(20.5).Within(1e-3),
                        "and U with U's");
        });
    }

    /// <summary>A firmware retraction's Z hop adds to the babystep, and the unretraction leaves the babystep in place</summary>
    /// <remarks>
    /// RRF truth: ToolOffsetTransform adds the tool's active Z hop to the babystep for the axes the tool's Z map names.
    /// Seen on the emulation bench with M207 S1 Z0.5: after G1 Z5 and M290 S0.1, G10 takes Z's machine position to 5.600
    /// and G11 brings it back to 5.100. This scenario also needs G10 and G11 firmware retraction
    /// </remarks>
    [Test]
    [Category("KnownGap")]
    public async Task AZHopAddsToTheBabystep()
    {
        await using Bench bench = await Bench.StartAsync(Machines.Xyze, Machines.OneTool, "M207 S1 Z0.5 F3000", Machines.Xyze.Homed);
        await bench.Host.ExecuteCodeAsync("G90");
        await bench.Host.ExecuteCodeAsync("G1 Z5 F600");
        await bench.Host.ExecuteCodeAsync("M400");
        await bench.Host.ExecuteCodeAsync("M290 S0.1");
        await bench.Host.ExecuteCodeAsync("M400");

        await bench.Host.ExecuteCodeAsync("G10");
        await bench.Host.ExecuteCodeAsync("M400");
        int hopped = bench.CanMaster.ScheduledSteps(Machines.ZDriver);
        await bench.Host.ExecuteCodeAsync("G11");
        await bench.Host.ExecuteCodeAsync("M400");

        Assert.Multiple(() =>
        {
            Assert.That(hopped, Is.EqualTo(5.6 * Machines.ZStepsPerMm).Within(1), "5 plus the 0.1 babystep plus the 0.5 hop");
            Assert.That(bench.CanMaster.ScheduledSteps(Machines.ZDriver), Is.EqualTo(5.1 * Machines.ZStepsPerMm).Within(1),
                        "the hop undone, the babystep kept");
        });
    }

    /// <summary>With mesh compensation on, the babystep and the mesh correction add up</summary>
    /// <remarks>
    /// RRF truth: the babystep is added in ToolOffsetTransform, before the bed compensation adds the mesh height. Seen on the
    /// emulation bench with a height map reading 0.1 everywhere (G29 S1): G1 X100 Y100 Z5 gives a Z count of 2040; after
    /// M290 S0.2 it is 2120, and after G1 Z6 it is 2520, that is 6 + 0.2 + 0.1 mm at 400 steps/mm. This scenario also needs
    /// G29 S1
    /// </remarks>
    [Test]
    [Category("KnownGap")]
    public async Task WithMeshCompensationTheBabystepAndTheMeshAddUp()
    {
        await using Bench bench = await Bench.With(Machines.Xyz, Machines.Xyz.Homed)
                                             .WithSd(sd => sd.WriteSys("heightmap.csv", Compensation.XyzSetup.HeightMapCsv))
                                             .StartAsync();
        await bench.Host.ExecuteCodeAsync("G29 S1");
        await bench.Host.ExecuteCodeAsync("G90");
        await bench.Host.ExecuteCodeAsync("G1 X100 Y100 Z5 F6000");
        await bench.Host.ExecuteCodeAsync("M400");
        await bench.Host.ExecuteCodeAsync("M290 S0.2");
        await bench.Host.ExecuteCodeAsync("M400");

        await bench.Host.ExecuteCodeAsync("G1 Z6 F600");
        await bench.Host.ExecuteCodeAsync("M400");

        Assert.That(bench.CanMaster.ScheduledSteps(Machines.ZDriver),
                    Is.EqualTo((6 + 0.2 + Compensation.XyzSetup.HeightMapError) * Machines.ZStepsPerMm).Within(1),
                    "Z ends at 6 plus the 0.2 babystep plus the 0.1 mesh correction");
    }

    /// <summary>A babystep given while a job is paused applies when it resumes</summary>
    /// <remarks>
    /// RRF truth: the pause keeps the restore point in user coordinates, and the resume moves back to it through
    /// ToolOffsetTransform with the babystep as it is then (GCodes4.cpp, resuming states). So a babystep given during the
    /// pause is carried by the job's moves after the resume. The emulation bench cannot pause a job at a chosen point, so
    /// this rests on the source
    /// </remarks>
    [Test]
    public async Task ABabystepGivenDuringAPauseAppliesAfterTheResume()
    {
        using SteppedTimeline timeline = new();
        await using Bench bench = await Bench.With(Machines.Xyz, Machines.Segmented, Machines.Xyz.Homed)
                                             .SteppedBy(timeline)
                                             .WithSd(sd =>
                                             {
                                                 sd.WriteSys("pause.g", "; no parking move\n");
                                                 sd.WriteGCode("job.gcode", "G90\nG1 X400 F6000\n");
                                             }).StartAsync();
        await timeline.WhileRunningAsync(() => bench.Host.ExecuteCodeAsync("M32 \"0:/gcodes/job.gcode\""));
        await bench.RunToPositionAsync(timeline, axis: 0, position: 100);
        await timeline.WhileRunningAsync(() => bench.Host.ExecuteCodeAsync("M25"));
        await timeline.WhileRunningAsync(() => bench.Host.WaitForStatusAsync(MachineStatus.Paused));

        string reply = await timeline.WhileRunningAsync(() => bench.Host.ExecuteCodeAsync("M290 S0.2"));
        await timeline.WhileRunningAsync(() => bench.Host.ExecuteCodeAsync("M24"));
        await timeline.WhileRunningAsync(() => bench.Host.WaitForStatusAsync(MachineStatus.Idle, 120_000));

        Assert.Multiple(async () =>
        {
            Assert.That(reply, Reply.IsEmpty);
            Assert.That(bench.CanMaster.ScheduledSteps(Machines.XDriver), Is.EqualTo(400 * Machines.XyStepsPerMm), "the job's move finished");
            Assert.That(bench.CanMaster.ScheduledSteps(Machines.ZDriver), Is.EqualTo(0.2 * Machines.ZStepsPerMm).Within(1),
                        "Z carries the babystep given during the pause");
            Assert.That(await bench.Host.ReadModelAsync(model => model.Move.Axes[2].UserPosition), Is.EqualTo(0.0).Within(1e-3));
        });
    }

    /// <summary>M290 waits while another input holds the movement lock</summary>
    /// <remarks>
    /// RRF truth: case 290 calls LockMovement before it changes an offset, so while another input holds the lock, as an
    /// M400 waiting for a move does, M290 waits for it. The emulation bench sends every step on one channel, so this rests
    /// on the source
    /// </remarks>
    [Test]
    [Category("KnownGap")]
    public async Task M290WaitsWhileAnotherInputHoldsTheMovementLock()
    {
        using SteppedTimeline timeline = new();
        await using Bench bench = await Bench.With(Machines.Xyz, Machines.Xyz.Homed).SteppedBy(timeline).StartAsync();
        await timeline.WhileRunningAsync(() => bench.Host.ExecuteCodeAsync("G90"));
        await bench.Host.ExecuteCodeAsync("G1 X10 F600");
        Task<string> m400 = bench.Host.ExecuteCodeAsync("M400");
        await Task.Delay(StandstillWaits.Settle);

        Task<string> babystep = bench.Host.ExecuteCodeAsync("M290 S0.1", DuetAPI.CodeChannel.Telnet);
        await Task.Delay(StandstillWaits.Settle);
        bool answeredWhileLocked = babystep.IsCompleted;
        await timeline.WhileRunningAsync(() => m400);
        string reply = await timeline.WhileRunningAsync(() => babystep);

        Assert.Multiple(async () =>
        {
            Assert.That(answeredWhileLocked, Is.False, "M290 on Telnet waited for HTTP's M400 to let go of movement");
            Assert.That(reply, Reply.IsEmpty);
            Assert.That(await bench.Host.ReadModelAsync(model => model.Move.Axes[2].Babystep), Is.EqualTo(0.1).Within(1e-4));
        });
    }

    /// <summary>After an X and Y babystep, an arc keeps its radius: its centre is offset as its end points are</summary>
    /// <remarks>
    /// RRF truth: the arc centre is converted with the babystep offsets added (GCodes.cpp, arcCentre), as the end points
    /// are, so the radius check passes. Seen on the emulation bench: after G1 X50 Y50, M290 X0.5 Y0.5 and M400,
    /// G2 X60 Y50 I5 J0 succeeds and ends with X's user position at 60.000 and machine position at 60.500, and Y's machine
    /// position at 50.500. This scenario also needs G2
    /// </remarks>
    [Test]
    [Category("KnownGap")]
    public async Task AfterAnXyBabystepAnArcKeepsItsRadius()
    {
        await using Bench bench = await Bench.StartAsync(Machines.Xyz, Machines.Xyz.Homed);
        await bench.Host.ExecuteCodeAsync("G90");
        await bench.Host.ExecuteCodeAsync("G1 X50 Y50 F6000");
        await bench.Host.ExecuteCodeAsync("M400");
        await bench.Host.ExecuteCodeAsync("M290 X0.5 Y0.5");
        await bench.Host.ExecuteCodeAsync("M400");

        string arc = await bench.Host.ExecuteCodeAsync("G2 X60 Y50 I5 J0 F6000");
        await bench.Host.ExecuteCodeAsync("M400");

        Assert.Multiple(async () =>
        {
            Assert.That(arc, Reply.IsEmpty);
            Assert.That(bench.CanMaster.ScheduledSteps(Machines.XDriver), Is.EqualTo(60.5 * Machines.XyStepsPerMm).Within(1));
            Assert.That(bench.CanMaster.ScheduledSteps(Machines.YDriver), Is.EqualTo(50.5 * Machines.XyStepsPerMm).Within(1));
            Assert.That(await bench.Host.ReadModelAsync(model => model.Move.Axes[0].UserPosition), Is.EqualTo(60.0).Within(1e-3));
        });
    }
}
