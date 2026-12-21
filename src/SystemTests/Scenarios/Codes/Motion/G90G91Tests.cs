using System.Threading.Tasks;
using DuetAPI;
using DuetAPI.ObjectModel;
using NUnit.Framework;
using static System.FormattableString;
using static SystemTests.Scenarios.Codes.Probes.ProbeSetup;

namespace SystemTests.Scenarios.Codes.Motion;

/// <summary>G90 and G91, absolute and relative axis coordinates</summary>
/// <remarks>
/// RRF truth (GCodes2.cpp case 90/91, 3.7-dev): each sets axesRelative in the input's machine state, which a macro copies
/// on entry and drops on exit. DoStraightMove adds a relative coordinate to the user position, or for an H move to the
/// raw coordinates; extruders follow M82/M83 instead. MacroStateTests covers config.g's mode reaching every input and a
/// macro's mode not reaching its caller; G53Tests covers G53 under G91; G92Tests covers G92 taking absolute values under
/// G91
/// </remarks>
[TestFixture]
[GCode("G90", "G91")]
public class G90G91Tests : BenchFixture
{
    /// <summary>Send a code and wait for the moves it queued to finish</summary>
    private static async Task<string> MoveAsync(Bench bench, string code)
    {
        string reply = await bench.Host.ExecuteCodeAsync(code);
        await bench.Host.ExecuteCodeAsync("M400");
        return reply;
    }

    /// <summary>An axis' machine position once it has settled at the expected value, or its last reading</summary>
    private static Task<double> MachinePositionAsync(Bench bench, int axis, double expected)
        => bench.Host.SettledNumberAsync(model => model.Move.Axes[axis].MachinePosition, expected, 1e-2);

    /// <summary>Whether an input's axes are relative</summary>
    private static async Task<bool> AxesRelativeAsync(Bench bench, CodeChannel channel)
    {
        int index = await bench.Host.InputIndexAsync(channel);
        return await bench.Host.ReadModelAsync(model => model.Inputs[index]!.AxesRelative);
    }

    /// <summary>
    /// G90 and G91 toggle the channel's axesRelative flag and change how the coordinates of the
    /// next moves are interpreted
    /// </summary>
    /// <remarks>RRF GCodes2.cpp case 90/91 writes gb.LatestMachineState().axesRelative, reported by
    /// GCodeBuffer.cpp inputs[].axesRelative</remarks>
    [Test]
    public async Task G90AndG91ToggleAxesRelative()
    {
        await using Bench bench = await Bench.StartAsync(Machines.Xye);
        int http = await bench.Host.InputIndexAsync();
        InputChannel? httpChannel = await bench.Host.ReadModelAsync(model => model.Inputs[http]);
        Axis axis = await bench.Host.ReadModelAsync(model => model.Move.Axes[0]);

        Assert.That(httpChannel?.AxesRelative, Is.False,
                    "the initial inputs[].axesRelative is false (RRF GCodeMachineState.cpp constructor)");

        await bench.Host.ExecuteCodeAsync("G91");
        Assert.That(httpChannel?.AxesRelative, Is.True,
                    "G91 sets inputs[].axesRelative (RRF GCodes2.cpp case 91)");

        await bench.Host.ExecuteCodeAsync("G1 X5 F6000");
        await bench.Host.ExecuteCodeAsync("G1 X5 F6000");
        await bench.Host.ExecuteCodeAsync("M400");
        Assert.That(await bench.Host.ReadModelAsync(model => model.Move.Axes[0].UserPosition), Is.EqualTo(10.0).Within(1e-3),
                    "two relative G1 X5 moves accumulate to move.axes[0].userPosition 10 (RRF Move.cpp userPosition)");

        await bench.Host.ExecuteCodeAsync("G90");
        Assert.That(httpChannel?.AxesRelative, Is.False,
                    "G90 clears inputs[].axesRelative (RRF GCodes2.cpp case 90)");

        await bench.Host.ExecuteCodeAsync("G1 X3 F6000");
        await bench.Host.ExecuteCodeAsync("M400");
        Assert.That(axis.UserPosition, Is.EqualTo(3.0).Within(1e-3),
                    "an absolute G1 X3 moves to move.axes[0].userPosition 3 (RRF Move.cpp userPosition)");
    }

    /// <summary>Each input has its own mode: G91 on one leaves the others absolute</summary>
    /// <remarks>
    /// RRF truth: axesRelative lives in each GCodeBuffer's machine state. The emulation bench sends every step on one
    /// channel, so this rests on the source
    /// </remarks>
    [Test]
    public async Task EachInputHasItsOwnMode()
    {
        await using Bench bench = await Bench.StartAsync(Machines.Xyz, Machines.Xyz.Homed);

        await bench.Host.ExecuteCodeAsync("G91", CodeChannel.Telnet);
        await MoveAsync(bench, "G1 X5 F6000");
        await MoveAsync(bench, "G1 X5");

        Assert.Multiple(async () =>
        {
            Assert.That(await AxesRelativeAsync(bench, CodeChannel.Telnet), Is.True, "Telnet is relative");
            Assert.That(await AxesRelativeAsync(bench, CodeChannel.HTTP), Is.False, "HTTP is not");
            Assert.That(await MachinePositionAsync(bench, 0, 5.0), Is.EqualTo(5.0).Within(1e-2), "HTTP's two G1 X5 were absolute");
        });
    }

    /// <summary>A macro starts in its caller's mode</summary>
    /// <remarks>
    /// RRF truth: a macro's machine state is a copy of its caller's. Seen on the emulation bench: under G91 at X3, a macro of
    /// G1 X5 ends at X8
    /// </remarks>
    [Test]
    public async Task AMacroStartsInItsCallersMode()
    {
        await using Bench bench = await Bench.With(Machines.Xyz, Machines.Xyz.Homed)
                                             .WithSd(sd => sd.WriteSys("move5.g", "G1 X5 F6000\n"))
                                             .StartAsync();
        await MoveAsync(bench, "G1 X3 F6000");
        await bench.Host.ExecuteCodeAsync("G91");

        await MoveAsync(bench, "M98 P\"move5.g\"");

        Assert.That(await MachinePositionAsync(bench, 0, 8.0), Is.EqualTo(8.0).Within(1e-2));
    }

    /// <summary>G91 in a macro ends with the macro</summary>
    /// <remarks>
    /// RRF truth: the macro's machine state is dropped when it returns. Seen on the emulation bench: under G90, after a macro
    /// of G91, inputs[].axesRelative is false and G1 X3 goes to X3. MacroStateTests covers the reverse, G90 in a macro
    /// under G91
    /// </remarks>
    [Test]
    public async Task G91InAMacroEndsWithTheMacro()
    {
        await using Bench bench = await Bench.With(Machines.Xyz, Machines.Xyz.Homed)
                                             .WithSd(sd => sd.WriteSys("rel.g", "G91\n"))
                                             .StartAsync();
        await MoveAsync(bench, "G1 X10 F6000");

        await bench.Host.ExecuteCodeAsync("M98 P\"rel.g\"");
        bool relative = await AxesRelativeAsync(bench, CodeChannel.HTTP);
        await MoveAsync(bench, "G1 X3");

        Assert.Multiple(async () =>
        {
            Assert.That(relative, Is.False);
            Assert.That(await MachinePositionAsync(bench, 0, 3.0), Is.EqualTo(3.0).Within(1e-2), "G1 X3 was absolute");
        });
    }

    /// <summary>A G91 left at the end of a job is the mode the next job starts in</summary>
    /// <remarks>
    /// RRF truth: the job's input keeps its machine state from one job to the next, and StartPrinting resets volumetric
    /// extrusion, the arc plane and inverse time mode but not axesRelative. Slicers set the mode at the start of a job, so
    /// this is the behaviour as it stands rather than one to rely on. The emulation bench does not run jobs here, so this
    /// rests on the source
    /// </remarks>
    [Test]
    public async Task AJobStartsInTheModeTheLastJobLeft()
    {
        await using Bench bench = await Bench.With(Machines.Xyz, Machines.Xyz.Homed)
                                             .WithSd(sd =>
                                             {
                                                 sd.WriteGCode("first.gcode", "G91\n");
                                                 sd.WriteGCode("second.gcode", "G1 X5 F6000\nG1 X5\n");
                                             })
                                             .StartAsync();

        await bench.Host.ExecuteCodeAsync("M32 \"0:/gcodes/first.gcode\"");
        await bench.Host.WaitForModelAsync(model => model.Job.LastFileName, "0:/gcodes/first.gcode", "the first job to end");
        await bench.Host.ExecuteCodeAsync("M32 \"0:/gcodes/second.gcode\"");
        await bench.Host.WaitForModelAsync(model => model.Job.LastFileName, "0:/gcodes/second.gcode", "the second job to end");

        Assert.That(await MachinePositionAsync(bench, 0, 10.0), Is.EqualTo(10.0).Within(1e-2), "the second job's two X5 were relative");
    }

    /// <summary>The rest of the line follows the new mode</summary>
    /// <remarks>Seen on the emulation bench: under G91 at X8, "G90 G1 X20" goes to X20</remarks>
    [Test]
    public async Task TheRestOfTheLineFollowsTheNewMode()
    {
        await using Bench bench = await Bench.StartAsync(Machines.Xyz, Machines.Xyz.Homed);
        await MoveAsync(bench, "G1 X8 F6000");
        await bench.Host.ExecuteCodeAsync("G91");

        await MoveAsync(bench, "G90 G1 X20");

        Assert.Multiple(async () =>
        {
            Assert.That(await MachinePositionAsync(bench, 0, 20.0), Is.EqualTo(20.0).Within(1e-2));
            Assert.That(await AxesRelativeAsync(bench, CodeChannel.HTTP), Is.False);
        });
    }

    /// <summary>G91 takes no parameters: an axis letter after it does not move anything</summary>
    /// <remarks>Seen on the emulation bench: "G91 X7" makes the input relative and X stays where it was</remarks>
    [Test]
    public async Task G91IgnoresAnAxisLetter()
    {
        await using Bench bench = await Bench.StartAsync(Machines.Xyz, Machines.Xyz.Homed);

        string reply = await MoveAsync(bench, "G91 X7");

        Assert.Multiple(async () =>
        {
            Assert.That(reply, Reply.IsEmpty);
            Assert.That(await AxesRelativeAsync(bench, CodeChannel.HTTP), Is.True);
            Assert.That(bench.CanMaster.ScheduledSteps(Machines.XDriver), Is.Zero, "X did not move");
        });
    }

    /// <summary>G0 is relative under G91 as G1 is</summary>
    /// <remarks>RRF truth: G0 and G1 both go through DoStraightMove</remarks>
    [Test]
    public async Task G0IsRelativeUnderG91()
    {
        await using Bench bench = await Bench.StartAsync(Machines.Xyz, Machines.Xyz.Homed);
        await bench.Host.ExecuteCodeAsync("G91");

        await MoveAsync(bench, "G0 X5");
        await MoveAsync(bench, "G0 X5");

        Assert.That(await MachinePositionAsync(bench, 0, 10.0), Is.EqualTo(10.0).Within(1e-2));
    }

    /// <summary>G91 does not make the extruder relative: M82 and M83 decide that</summary>
    /// <remarks>
    /// RRF truth: the extruder reads drivesRelative, which G91 leaves alone. Seen on the emulation bench: with M82 under
    /// G91, two G1 E5 leave the extruder at 5 and inputs[].drivesRelative false. Here the extrusion sent is checked, as
    /// move.extruders[].position is covered by G92Tests
    /// </remarks>
    [Test]
    public async Task G91DoesNotMakeTheExtruderRelative()
    {
        await using Bench bench = await Bench.StartAsync(Machines.Xyze, Machines.OneTool, Machines.Xyze.Homed);
        await bench.Host.ExecuteCodeAsync("M82");
        await bench.Host.ExecuteCodeAsync("G91");

        await MoveAsync(bench, "G1 E5 F600");
        await MoveAsync(bench, "G1 E5");
        int http = await bench.Host.InputIndexAsync();

        Assert.Multiple(async () =>
        {
            Assert.That(bench.CanMaster.ScheduledExtrusion(Machines.EDriver), Is.EqualTo(5 * Machines.EStepsPerMm).Within(1e-2f),
                        "5 mm in all: the second G1 E5 was absolute and extruded nothing");
            Assert.That(await bench.Host.ReadModelAsync(model => model.Inputs[http]!.DrivesRelative), Is.False);
        });
    }

    /// <summary>A relative move goes the distance given, whatever the workplace offset</summary>
    /// <remarks>
    /// RRF truth: a relative coordinate is added to the user position, which already carries the offset. Seen on the
    /// emulation bench: with G10 L2 P1 X20 and G54, G91 G1 X5 from machine 0 makes the user position -15 and the machine
    /// position 5
    /// </remarks>
    [Test]
    public async Task ARelativeMoveIgnoresTheWorkplaceOffset()
    {
        await using Bench bench = await Bench.StartAsync(Machines.Xyz, Machines.Xyz.Homed);
        await bench.Host.ExecuteCodeAsync("G10 L2 P1 X20");
        await bench.Host.ExecuteCodeAsync("G54");
        await bench.Host.ExecuteCodeAsync("G91");

        await MoveAsync(bench, "G1 X5 F6000");

        Assert.Multiple(async () =>
        {
            Assert.That(await MachinePositionAsync(bench, 0, 5.0), Is.EqualTo(5.0).Within(1e-2));
            Assert.That(await bench.Host.ReadModelAsync(model => model.Move.Axes[0].UserPosition), Is.EqualTo(-15.0f).Within(1e-2f));
        });
    }

    /// <summary>A relative move goes the distance given, whatever the tool offset</summary>
    /// <remarks>
    /// RRF truth: as for the workplace offset, the relative coordinate is added to the user position. Seen on the emulation
    /// bench: with tool 1's X offset 5 selected, G91 G1 X5 from machine 0 goes to machine 5
    /// </remarks>
    [Test]
    public async Task ARelativeMoveIgnoresTheToolOffset()
    {
        await using Bench bench = await Bench.StartAsync(Machines.Xyze, "M563 P0 D0\nG10 P0 X5", Machines.Xyze.Homed);
        await bench.Host.ExecuteCodeAsync("T0 P0");
        await bench.Host.ExecuteCodeAsync("G91");

        await MoveAsync(bench, "G1 X5 F6000");

        Assert.That(await MachinePositionAsync(bench, 0, 5.0), Is.EqualTo(5.0).Within(1e-2));
    }

    /// <summary>G90.1 and G91.1 are not supported, and leave the mode as it was</summary>
    /// <remarks>
    /// Seen on the emulation bench: under G90, G91.1 and G90.1 each warn "Command is not supported" and
    /// inputs[].axesRelative stays false
    /// </remarks>
    [TestCase("G90.1")]
    [TestCase("G91.1")]
    public async Task TheFractionalFormsAreNotSupported(string code)
    {
        await using Bench bench = await Bench.StartAsync(Machines.Xyz);

        Assert.Multiple(async () =>
        {
            Assert.That(await bench.Host.ExecuteCodeAsync(code), Reply.IsWarning("Command is not supported"));
            Assert.That(await AxesRelativeAsync(bench, CodeChannel.HTTP), Is.False);
        });
    }

    /// <summary>Under G20, each relative step is converted from inches once</summary>
    /// <remarks>
    /// RRF truth: GetDistance converts the coordinate to mm before DoStraightMove adds it to the user position, or for an H
    /// move to the raw coordinates. Seen on the emulation bench: under G20 and G91, two G1 X1 end at 50.8 mm, and a G1 H2
    /// X1 after them at 76.2 mm
    /// </remarks>
    [Test]
    public async Task UnderG20EachRelativeStepIsInInches()
    {
        await using Bench bench = await Bench.StartAsync(Machines.Xyz, Machines.Xyz.Homed);
        await bench.Host.ExecuteCodeAsync("G20");
        await bench.Host.ExecuteCodeAsync("G91");

        await MoveAsync(bench, "G1 X1 F100");
        await MoveAsync(bench, "G1 X1");
        double afterTwo = await MachinePositionAsync(bench, 0, 50.8);
        await MoveAsync(bench, "G1 H2 X1");

        Assert.Multiple(async () =>
        {
            Assert.That(afterTwo, Is.EqualTo(50.8).Within(1e-2), "two 1 inch steps");
            Assert.That(await MachinePositionAsync(bench, 0, 76.2), Is.EqualTo(76.2).Within(1e-2), "and a third as an H move");
        });
    }

    /// <summary>A relative step is scaled once by M579</summary>
    /// <remarks>
    /// RRF truth: the step is added to the user position, which the axis scale factor then scales. Seen on the emulation
    /// bench: with M579 X2, G91 G1 X5 from 0 goes to machine 10, user 5
    /// </remarks>
    [Test]
    [Category("KnownGap")]
    public async Task ARelativeStepIsScaledOnceByM579()
    {
        await using Bench bench = await Bench.StartAsync(Machines.Xyz, Machines.Xyz.Homed);
        await bench.Host.ExecuteCodeAsync("M579 X2");
        await bench.Host.ExecuteCodeAsync("G91");

        await MoveAsync(bench, "G1 X5 F6000");

        Assert.Multiple(async () =>
        {
            Assert.That(await MachinePositionAsync(bench, 0, 10.0), Is.EqualTo(10.0).Within(1e-2));
            Assert.That(await bench.Host.ReadModelAsync(model => model.Move.Axes[0].UserPosition), Is.EqualTo(5.0f).Within(1e-2f));
        });
    }

    /// <summary>Under G20, a relative step of a rotary axis is in degrees, while a linear axis on the same line is in inches</summary>
    /// <remarks>
    /// RRF truth: DoStraightMove reads a rotary axis with GetFValue and a linear one with GetDistance. Seen on the emulation
    /// bench: under G20 and G91, G1 A1 turns A to 1 degree, and G1 X1 A1 after it ends at X25.4 and A2
    /// </remarks>
    [Test]
    public async Task UnderG20ARelativeRotaryStepIsInDegrees()
    {
        await using Bench bench = await Bench.StartAsync(Machines.Xyz, Machines.RotaryA, "G92 X0 Y0 Z0 A0");
        await bench.Host.ExecuteCodeAsync("G20");
        await bench.Host.ExecuteCodeAsync("G91");

        await MoveAsync(bench, "G1 A1 F100");
        double aAfterOne = await MachinePositionAsync(bench, 3, 1.0);
        await MoveAsync(bench, "G1 X1 A1");

        Assert.Multiple(async () =>
        {
            Assert.That(aAfterOne, Is.EqualTo(1.0).Within(1e-2), "1 degree, not 25.4");
            Assert.That(await MachinePositionAsync(bench, 0, 25.4), Is.EqualTo(25.4).Within(1e-2), "X took 1 inch");
            Assert.That(await MachinePositionAsync(bench, 3, 2.0), Is.EqualTo(2.0).Within(1e-2), "and A another degree");
        });
    }

    /// <summary>A straight probe's target is relative under G91</summary>
    /// <remarks>
    /// RRF truth: GCodes::StraightProbe adds the target to the user position under G91. Seen on the emulation bench: under
    /// G91 from Z10, G38.3 Z-5 with the probe never triggering ends at Z5
    /// </remarks>
    [Test]
    [Category("KnownGap")]
    public async Task AStraightProbesTargetIsRelativeUnderG91()
    {
        await using Bench bench = await Bench.StartAsync(Machines.Xyz, ProbeLine, "G92 X0 Y0 Z10");
        await bench.Host.ExecuteCodeAsync("G91");

        string reply = await MoveAsync(bench, "G38.3 Z-5 F300");

        Assert.Multiple(async () =>
        {
            Assert.That(reply, Reply.IsEmpty);
            Assert.That(await MachinePositionAsync(bench, 2, 5.0), Is.EqualTo(5.0).Within(1e-2), "not -5");
        });
    }

    /// <summary>G30 P takes its X and Y as absolute positions, even under G91</summary>
    /// <remarks>
    /// RRF truth: ExecuteG30 reads the point's X and Y with GetFValue and does not look at axesRelative. Seen on the
    /// emulation bench: under G91 from X5, G30 P0 X10 Y20 Z-99999 probes at X10 Y20
    /// </remarks>
    [Test]
    public async Task G30PTakesAbsolutePositionsUnderG91()
    {
        const float startZ = 6.5f, bed = 4.0f;
        await using Bench bench = await Bench.StartAsync(Machines.Xyz, $"{ProbeLine} H5 F300 T600\nG31 K0 Z1.5 P500");
        await bench.Host.ExecuteCodeAsync(Invariant($"G92 X5 Y0 Z{startZ}"));
        await bench.Host.ExecuteCodeAsync("G91");

        int before = bench.CanMaster.ScheduledMoves().Count;
        string reply = await TapBedAsync(bench, bench.Host.ExecuteCodeAsync("G30 P0 X10 Y20 Z-99999", timeoutMs: 60_000), before, startZ, _ => bed);

        Assert.Multiple(async () =>
        {
            Assert.That(reply, Reply.IsNotError);
            Assert.That(await MachinePositionAsync(bench, 0, 10.0), Is.EqualTo(10.0).Within(1e-2), "X10, not 15");
            Assert.That(await MachinePositionAsync(bench, 1, 20.0), Is.EqualTo(20.0).Within(1e-2));
        });
    }

    /// <summary>An arc's end is relative under G91</summary>
    /// <remarks>
    /// RRF truth: DoArcMove adds the end coordinates to the start under G91; I and J are always relative. Seen on the
    /// emulation bench: from X10 Y25 under G91, G2 X20 Y0 I10 J0 ends at X30 Y25
    /// </remarks>
    [Test]
    [Category("KnownGap")]
    public async Task AnArcsEndIsRelativeUnderG91()
    {
        await using Bench bench = await Bench.StartAsync(Machines.Xyz, Machines.Xyz.Homed);
        await MoveAsync(bench, "G1 X10 Y25 F6000");
        await bench.Host.ExecuteCodeAsync("G91");

        string reply = await MoveAsync(bench, "G2 X20 Y0 I10 J0");

        Assert.Multiple(async () =>
        {
            Assert.That(reply, Reply.IsEmpty);
            Assert.That(await MachinePositionAsync(bench, 0, 30.0), Is.EqualTo(30.0).Within(1e-2));
            Assert.That(await MachinePositionAsync(bench, 1, 25.0), Is.EqualTo(25.0).Within(1e-2));
        });
    }

    /// <summary>G1 R goes to the saved position plus the value given, even under G91</summary>
    /// <remarks>
    /// RRF truth: DoStraightMove takes a restore point before it looks at axesRelative. Seen on the emulation bench: with
    /// G60 S1 saved at X10 Y5 and the head at X20 Y15, under G91, G1 R1 X0 goes to X10 and leaves Y at 15, and G1 R1 X0 Y0
    /// then brings Y to 5
    /// </remarks>
    [Test]
    [Category("KnownGap")]
    public async Task G1RIgnoresG91()
    {
        await using Bench bench = await Bench.StartAsync(Machines.Xyz, Machines.Xyz.Homed);
        await MoveAsync(bench, "G1 X10 Y5 F6000");
        await bench.Host.ExecuteCodeAsync("G60 S1");
        await MoveAsync(bench, "G1 X20 Y15");
        await bench.Host.ExecuteCodeAsync("G91");

        await MoveAsync(bench, "G1 R1 X0");
        double x = await MachinePositionAsync(bench, 0, 10.0);
        double yAfterX = await MachinePositionAsync(bench, 1, 15.0);
        await MoveAsync(bench, "G1 R1 X0 Y0");

        Assert.Multiple(async () =>
        {
            Assert.That(x, Is.EqualTo(10.0).Within(1e-2), "X went to the saved 10, not 20 + 0");
            Assert.That(yAfterX, Is.EqualTo(15.0).Within(1e-2), "Y, not named, stayed");
            Assert.That(await MachinePositionAsync(bench, 1, 5.0), Is.EqualTo(5.0).Within(1e-2), "named, Y went to the saved 5");
        });
    }

    /// <summary>A helical arc's extra axis is relative under G91 too</summary>
    /// <remarks>
    /// RRF truth: DoArcMove adds each axis outside the arc's plane to the user position under G91. Seen on the emulation
    /// bench: from X10 Y25 Z0 under G91, G2 X20 Y0 Z3 I10 J0 ends at Z3, and G2 X-20 Y0 Z3 I-10 J0 after it at Z6
    /// </remarks>
    [Test]
    [Category("KnownGap")]
    public async Task AHelicalArcsZIsRelativeUnderG91()
    {
        await using Bench bench = await Bench.StartAsync(Machines.Xyz, Machines.Xyz.Homed);
        await MoveAsync(bench, "G1 X10 Y25 F6000");
        await bench.Host.ExecuteCodeAsync("G91");

        await MoveAsync(bench, "G2 X20 Y0 Z3 I10 J0");
        double zAfterOne = await MachinePositionAsync(bench, 2, 3.0);
        await MoveAsync(bench, "G2 X-20 Y0 Z3 I-10 J0");

        Assert.Multiple(async () =>
        {
            Assert.That(zAfterOne, Is.EqualTo(3.0).Within(1e-2));
            Assert.That(await MachinePositionAsync(bench, 2, 6.0), Is.EqualTo(6.0).Within(1e-2));
        });
    }

    /// <summary>A G1 H move is relative under G91 too</summary>
    /// <remarks>
    /// RRF truth: an H move adds a relative coordinate to the raw coordinates. Seen on the emulation bench: under G91,
    /// G1 H2 X5 from machine X10 goes to 15
    /// </remarks>
    [Test]
    public async Task AnHMoveIsRelativeUnderG91()
    {
        await using Bench bench = await Bench.StartAsync(Machines.Xyz, Machines.Xyz.Homed);
        await bench.Host.ExecuteCodeAsync("G91");

        await MoveAsync(bench, "G1 H2 X5 F6000");
        await MoveAsync(bench, "G1 H2 X5");

        Assert.That(await MachinePositionAsync(bench, 0, 10.0), Is.EqualTo(10.0).Within(1e-2));
    }

    /// <summary>On a delta, a G1 H move must be relative</summary>
    /// <remarks>
    /// RRF truth: DoStraightMove refuses an H move to absolute positions on a linear delta. Seen on the emulation bench: on
    /// a delta, G1 H2 X5 under G90 is "attempt to move individual motors of a delta machine to absolute positions", and
    /// under G91 it moves. Only the refusal is checked, as the wording is G1's
    /// </remarks>
    [Test]
    public async Task OnADeltaAnHMoveMustBeRelative()
    {
        await using Bench bench = await Bench.StartAsync(Machines.Xyz, "M92 X80 Y80 Z80\nM665 L300 R150 B100 H300");
        await bench.Host.ExecuteCodeAsync("G92 X0 Y0 Z100");
        await bench.Host.ExecuteCodeAsync("G90");

        string absolute = await MoveAsync(bench, "G1 H2 X5 F600");
        int stepsAfterAbsolute = bench.CanMaster.ScheduledSteps(Machines.XDriver);
        await bench.Host.ExecuteCodeAsync("G91");
        string relative = await MoveAsync(bench, "G1 H2 X5");

        Assert.Multiple(() =>
        {
            Assert.That(absolute, Reply.IsError(), "G90");
            Assert.That(stepsAfterAbsolute, Is.Zero, "and the X tower did not move");
            Assert.That(relative, Reply.IsEmpty, "G91");
            Assert.That(bench.CanMaster.ScheduledSteps(Machines.XDriver), Is.EqualTo(400), "and the X tower moved 5 mm");
        });
    }
}
