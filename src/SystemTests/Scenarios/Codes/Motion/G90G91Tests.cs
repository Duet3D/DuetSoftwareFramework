using System.Threading.Tasks;
using DuetAPI;
using DuetAPI.ObjectModel;
using NUnit.Framework;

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
