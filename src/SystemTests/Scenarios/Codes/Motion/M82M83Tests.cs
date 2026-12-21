using System;
using System.Globalization;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using DuetAPI;
using DuetAPI.ObjectModel;
using NUnit.Framework;
using static System.FormattableString;

namespace SystemTests.Scenarios.Codes.Motion;

/// <summary>M82 and M83, absolute and relative extrusion</summary>
/// <remarks>
/// RRF truth (GCodes2.cpp case 82/83, 3.7-dev): each sets drivesRelative in the input's machine state, which a macro
/// copies on entry and drops on exit. LoadExtrusionAndFeedrateFromGCode takes an E value as a distance under M83 and as a
/// target from the virtual extruder position under M82, after converting it from inches and before the volumetric and
/// M221 factors; several E values are refused under M82. MacroStateTests covers config.g's mode reaching every input and
/// a macro's mode not reaching its caller; G92Tests covers G92 E; G90G91Tests covers G91 leaving the extruder alone
/// </remarks>
[TestFixture]
[GCode("M82", "M83")]
public class M82M83Tests : BenchFixture
{
    /// <summary>Extrusion starts out absolute, as after M82</summary>
    /// <remarks>RRF GCodeMachineState.cpp initialises drivesRelative to false, reported by
    /// GCodeBuffer.cpp inputs[].drivesRelative</remarks>
    [Test]
    public async Task DrivesRelativeDefaultsToAbsolute()
    {
        await using Bench bench = await Bench.StartAsync();
        int http = await bench.Host.InputIndexAsync();

        Assert.That(await bench.Host.ReadModelAsync(model => model.Inputs[http]?.DrivesRelative), Is.False,
                    "the initial inputs[].drivesRelative is false (RRF GCodeMachineState.cpp constructor)");
    }

    /// <summary>
    /// M82 and M83 toggle the channel's drivesRelative flag, and the flag decides whether an E
    /// coordinate is a target or a distance, observed in the extruder steps the boards are sent
    /// </summary>
    /// <remarks>RRF GCodes2.cpp case 82/83 writes gb.LatestMachineState().drivesRelative, reported
    /// by GCodeBuffer.cpp inputs[].drivesRelative</remarks>
    [Test]
    public async Task M82AndM83ToggleDrivesRelative()
    {
        // Extrusion needs a selected tool; tool 0 drives extruder 0 and has no heater
        await using Bench bench = await Bench.StartAsync(Machines.Xye, "M563 P0 D0");
        int http = await bench.Host.InputIndexAsync();
        InputChannel? httpChannel = await bench.Host.ReadModelAsync(model => model.Inputs[http]);
        await bench.Host.ExecuteCodeAsync("T0");

        await bench.Host.ExecuteCodeAsync("M83");
        Assert.That(httpChannel?.DrivesRelative, Is.True,
                    "M83 sets inputs[].drivesRelative (RRF GCodes2.cpp case 83)");

        // Two relative E1 moves extrude 2 mm
        await bench.Host.ExecuteCodeAsync("G1 E1 F300");
        await bench.Host.ExecuteCodeAsync("G1 E1 F300");
        await bench.Host.ExecuteCodeAsync("M400");
        Assert.That(bench.CanMaster.ScheduledExtrusion(Machines.EDriver), Is.EqualTo(2 * Machines.EStepsPerMm).Within(1e-2f),
                    "M83 makes G1 E1 a 1 mm extrusion each time (RRF GCodes2.cpp case 83)");

        await bench.Host.ExecuteCodeAsync("M82");
        Assert.That(httpChannel?.DrivesRelative, Is.False,
                    "M82 clears inputs[].drivesRelative (RRF GCodes2.cpp case 82)");

        // In absolute mode E2 is a target: one 2 mm extrusion, then a repeat that adds nothing
        await bench.Host.ExecuteCodeAsync("G92 E0");
        await bench.Host.ExecuteCodeAsync("G1 E2 F300");
        await bench.Host.ExecuteCodeAsync("G1 E2 F300");
        await bench.Host.ExecuteCodeAsync("M400");
        Assert.That(bench.CanMaster.ScheduledExtrusion(Machines.EDriver), Is.EqualTo(4 * Machines.EStepsPerMm).Within(1e-2f),
                    "M82 makes G1 E2 an absolute target, so repeating it extrudes nothing more (RRF GCodes2.cpp case 82)");
    }

    /// <summary>A bench with one extruder on a selected tool, and cold extrusion allowed</summary>
    private static Task<Bench> StartWithToolAsync(params ConfigPart[] extra)
        => Bench.StartAsync([Machines.Xye, Machines.OneTool, .. extra]);

    /// <summary>Send a code and wait for the moves it queued to finish</summary>
    private static async Task<string> MoveAsync(Bench bench, string code)
    {
        string reply = await bench.Host.ExecuteCodeAsync(code);
        await bench.Host.ExecuteCodeAsync("M400");
        return reply;
    }

    /// <summary>The net extrusion sent for the extruder, mm</summary>
    private static float Extruded(Bench bench, byte driver = Machines.EDriver)
        => bench.CanMaster.ScheduledExtrusion(driver) / Machines.EStepsPerMm;

    /// <summary>Whether an input's extrusion is relative</summary>
    private static async Task<bool> DrivesRelativeAsync(Bench bench, CodeChannel channel)
    {
        int index = await bench.Host.InputIndexAsync(channel);
        return await bench.Host.ReadModelAsync(model => model.Inputs[index]!.DrivesRelative);
    }

    /// <summary>Each input has its own mode: M83 on one leaves the others absolute</summary>
    /// <remarks>
    /// RRF truth: drivesRelative lives in each GCodeBuffer's machine state. The emulation bench sends every step on one
    /// channel, so this rests on the source
    /// </remarks>
    [Test]
    public async Task EachInputHasItsOwnMode()
    {
        await using Bench bench = await StartWithToolAsync();

        await bench.Host.ExecuteCodeAsync("M83", CodeChannel.Telnet);
        await MoveAsync(bench, "G1 E5 F600");
        await MoveAsync(bench, "G1 E5");

        Assert.Multiple(async () =>
        {
            Assert.That(await DrivesRelativeAsync(bench, CodeChannel.Telnet), Is.True, "Telnet is relative");
            Assert.That(await DrivesRelativeAsync(bench, CodeChannel.HTTP), Is.False, "HTTP is not");
            Assert.That(Extruded(bench), Is.EqualTo(5.0f).Within(1e-2f), "HTTP's two E5 were absolute");
        });
    }

    /// <summary>A macro starts in its caller's mode</summary>
    /// <remarks>Seen on the emulation bench: under M83, a macro of G1 E5 extrudes 5 mm</remarks>
    [Test]
    public async Task AMacroStartsInItsCallersMode()
    {
        await using Bench bench = await Bench.With(Machines.Xye, Machines.OneTool)
                                             .WithSd(sd => sd.WriteSys("e5.g", "G1 E5 F600\n"))
                                             .StartAsync();
        await bench.Host.ExecuteCodeAsync("M83");

        await MoveAsync(bench, "M98 P\"e5.g\"");
        await MoveAsync(bench, "M98 P\"e5.g\"");

        Assert.That(Extruded(bench), Is.EqualTo(10.0f).Within(1e-2f), "each macro's E5 was relative");
    }

    /// <summary>M83 in a macro ends with the macro</summary>
    /// <remarks>
    /// Seen on the emulation bench: under M82, after a macro of M83, inputs[].drivesRelative is false. MacroStateTests
    /// covers the reverse, M82 in a macro under M83
    /// </remarks>
    [Test]
    public async Task M83InAMacroEndsWithTheMacro()
    {
        await using Bench bench = await Bench.With(Machines.Xye, Machines.OneTool)
                                             .WithSd(sd => sd.WriteSys("rel.g", "M83\n"))
                                             .StartAsync();

        await bench.Host.ExecuteCodeAsync("M98 P\"rel.g\"");
        bool relative = await DrivesRelativeAsync(bench, CodeChannel.HTTP);
        await MoveAsync(bench, "G1 E5 F600");
        await MoveAsync(bench, "G1 E5");

        Assert.Multiple(() =>
        {
            Assert.That(relative, Is.False);
            Assert.That(Extruded(bench), Is.EqualTo(5.0f).Within(1e-2f), "the two E5 were absolute");
        });
    }

    /// <summary>After M82, a target counts from where the relative moves before it left the extruder</summary>
    /// <remarks>
    /// RRF truth: relative moves add to the virtual extruder position too. Seen on the emulation bench: after M83 G1 E5,
    /// M82 G1 E7 extrudes 2 mm more, 7 in all
    /// </remarks>
    [Test]
    public async Task AfterM82ATargetCountsFromWhereRelativeMovesLeftIt()
    {
        await using Bench bench = await StartWithToolAsync();
        await bench.Host.ExecuteCodeAsync("M83");
        await MoveAsync(bench, "G1 E5 F600");
        await bench.Host.ExecuteCodeAsync("M82");

        await MoveAsync(bench, "G1 E7");

        Assert.That(Extruded(bench), Is.EqualTo(7.0f).Within(1e-2f));
    }

    /// <summary>Under M82, a target below the extruder's position retracts</summary>
    /// <remarks>Seen on the emulation bench: under M82, G1 E7 then G1 E3 leaves the extruder at 3</remarks>
    [Test]
    public async Task UnderM82ATargetBelowThePositionRetracts()
    {
        await using Bench bench = await StartWithToolAsync();
        await bench.Host.ExecuteCodeAsync("M82");

        await MoveAsync(bench, "G1 E7 F600");
        await MoveAsync(bench, "G1 E3");

        Assert.That(Extruded(bench), Is.EqualTo(3.0f).Within(1e-2f), "7 out and 4 back");
    }

    /// <summary>M82 and M83 take no parameters: an E after them extrudes nothing</summary>
    /// <remarks>Seen on the emulation bench: M83 E5 makes the input relative and the extruder does not move</remarks>
    [TestCase("M83 E5")]
    [TestCase("M82 E5")]
    public async Task AnELetterAfterTheCodeExtrudesNothing(string code)
    {
        await using Bench bench = await StartWithToolAsync();

        string reply = await MoveAsync(bench, code);

        Assert.Multiple(() =>
        {
            Assert.That(reply, Reply.IsEmpty);
            Assert.That(Extruded(bench), Is.Zero);
        });
    }

    /// <summary>M82.1 and M83.1 are not supported, and leave the mode as it was</summary>
    /// <remarks>Seen on the emulation bench: under M83, M83.1 and M82.1 each warn "Command is not supported" and the input stays relative</remarks>
    [TestCase("M82.1")]
    [TestCase("M83.1")]
    public async Task TheFractionalFormsAreNotSupported(string code)
    {
        await using Bench bench = await StartWithToolAsync();
        await bench.Host.ExecuteCodeAsync("M83");

        Assert.Multiple(async () =>
        {
            Assert.That(await bench.Host.ExecuteCodeAsync(code), Reply.IsWarning("Command is not supported"));
            Assert.That(await DrivesRelativeAsync(bench, CodeChannel.HTTP), Is.True);
        });
    }

    /// <summary>A tool with two extruders, each given its own drive on the driver board</summary>
    private static readonly string TwoExtruderTool = Invariant(
        $"M584 E{Expansion.Driver(Machines.DriverBoard, Machines.EDriver)}:{Expansion.Driver(Machines.DriverBoard, Machines.ADriver)}\nM92 E{Machines.EStepsPerMm}:{Machines.EStepsPerMm}\nM563 P0 D0:1\nT0");

    /// <summary>Several E values are refused under M82, and nothing is extruded</summary>
    /// <remarks>
    /// RRF truth: "multiple E parameters in G1 commands are not supported in absolute extrusion mode". Seen on the
    /// emulation bench with a two-extruder tool: under M82, G1 E1:1 is refused. Only the refusal is checked, as the wording
    /// is G1's
    /// </remarks>
    [Test]
    public async Task SeveralEValuesAreRefusedUnderM82()
    {
        await using Bench bench = await Bench.StartAsync(Machines.Xye, TwoExtruderTool);
        await bench.Host.ExecuteCodeAsync("M82");

        string reply = await MoveAsync(bench, "G1 E1:1 F600");

        Assert.Multiple(() =>
        {
            Assert.That(reply, Reply.IsError());
            Assert.That(Extruded(bench, Machines.EDriver), Is.Zero);
            Assert.That(Extruded(bench, Machines.ADriver), Is.Zero);
        });
    }

    /// <summary>Under M83, several E values drive each extruder by its own amount</summary>
    /// <remarks>Seen on the emulation bench with a two-extruder tool: under M83, G1 E1:2 moves the first extruder 1 mm and the second 2 mm</remarks>
    [Test]
    public async Task UnderM83SeveralEValuesDriveEachExtruder()
    {
        await using Bench bench = await Bench.StartAsync(Machines.Xye, TwoExtruderTool);
        await bench.Host.ExecuteCodeAsync("M83");

        string reply = await MoveAsync(bench, "G1 E1:2 F600");

        Assert.Multiple(() =>
        {
            Assert.That(reply, Reply.IsEmpty);
            Assert.That(Extruded(bench, Machines.EDriver), Is.EqualTo(1.0f).Within(1e-2f));
            Assert.That(Extruded(bench, Machines.ADriver), Is.EqualTo(2.0f).Within(1e-2f));
        });
    }

    /// <summary>Under M82, a mixing tool splits each move's difference from the last target by its mix</summary>
    /// <remarks>
    /// RRF truth: the requested amount, the difference under M82, is multiplied by each drive's mix. Seen on the emulation
    /// bench with a two-extruder tool mixed 0.5:0.5: under M82, G1 E4 moves each extruder 2 mm, and G1 E2 then takes 1 mm
    /// back from each. Retraction under M82 is covered by G10G11RetractionTests
    /// </remarks>
    [Test]
    public async Task UnderM82AMixingToolSplitsTheDifference()
    {
        await using Bench bench = await Bench.StartAsync(Machines.Xye, TwoExtruderTool, "M567 P0 E0.5:0.5");
        await bench.Host.ExecuteCodeAsync("M82");

        await MoveAsync(bench, "G1 E4 F600");
        (float, float) afterFour = (Extruded(bench, Machines.EDriver), Extruded(bench, Machines.ADriver));
        await MoveAsync(bench, "G1 E2");

        Assert.Multiple(() =>
        {
            Assert.That(afterFour.Item1, Is.EqualTo(2.0f).Within(1e-2f), "half of E4 to the first extruder");
            Assert.That(afterFour.Item2, Is.EqualTo(2.0f).Within(1e-2f), "and half to the second");
            Assert.That(Extruded(bench, Machines.EDriver), Is.EqualTo(1.0f).Within(1e-2f), "E2 took half of the 2 back from the first");
            Assert.That(Extruded(bench, Machines.ADriver), Is.EqualTo(1.0f).Within(1e-2f), "and from the second");
        });
    }

    /// <summary>More E values than the tool has extruders are refused, and nothing is extruded</summary>
    /// <remarks>
    /// RRF truth: GetFloatArray is given room for the tool's drive count. Seen on the emulation bench: under M83 with a
    /// one-extruder tool, G1 E1:2 is "array too long for parameter 'E'"
    /// </remarks>
    [Test]
    public async Task MoreEValuesThanTheToolHasExtrudersAreRefused()
    {
        await using Bench bench = await StartWithToolAsync();
        await bench.Host.ExecuteCodeAsync("M83");

        string reply = await MoveAsync(bench, "G1 E1:2 F600");

        Assert.Multiple(() =>
        {
            Assert.That(reply, Reply.IsError(CodeErrors.ArrayTooLong('E')));
            Assert.That(Extruded(bench), Is.Zero);
        });
    }

    /// <summary>Under M83, M221 scales each printing move's amount, and leaves an extruder-only move alone</summary>
    /// <remarks>
    /// RRF truth: as under M82, the factor applies only to a move that also moves an axis. Seen on the emulation bench:
    /// under M83 with M221 S50, G1 X10 E10 extrudes 5 mm and G1 E10 after it 10 mm
    /// </remarks>
    [Test]
    public async Task UnderM83TheExtrusionFactorScalesEachPrintingMove()
    {
        await using Bench bench = await StartWithToolAsync(Machines.Xye.Homed);
        await bench.Host.ExecuteCodeAsync("M83");
        await bench.Host.ExecuteCodeAsync("M221 S50");

        await MoveAsync(bench, "G1 X10 E10 F600");
        float afterPrinting = Extruded(bench);
        await MoveAsync(bench, "G1 E10");

        Assert.Multiple(() =>
        {
            Assert.That(afterPrinting, Is.EqualTo(5.0f).Within(1e-2f), "half of the printing move's 10");
            Assert.That(Extruded(bench), Is.EqualTo(15.0f).Within(1e-2f), "and all of the extruder-only move's");
        });
    }

    /// <summary>Under M83 with M200, an E value is a volume</summary>
    /// <remarks>Seen on the emulation bench: under M83 with M200 D1.75, G1 E2.405 extrudes 1 mm</remarks>
    [Test]
    [Category("KnownGap")]
    public async Task UnderM83WithM200AnEValueIsAVolume()
    {
        await using Bench bench = await StartWithToolAsync();
        await bench.Host.ExecuteCodeAsync("M83");
        await bench.Host.ExecuteCodeAsync("M200 D1.75");

        await MoveAsync(bench, "G1 E2.405 F600");

        Assert.That(Extruded(bench), Is.EqualTo(1.0f).Within(1e-2f));
    }

    /// <summary>Under G20, an E value is in inches</summary>
    /// <remarks>RRF truth: the E value goes through ConvertDistance. Seen on the emulation bench: under M83 and G20, G1 E1 extrudes 25.4 mm</remarks>
    [Test]
    public async Task UnderG20AnEValueIsInInches()
    {
        await using Bench bench = await StartWithToolAsync();
        await bench.Host.ExecuteCodeAsync("M83");
        await bench.Host.ExecuteCodeAsync("G20");

        await MoveAsync(bench, "G1 E1 F100");

        Assert.That(Extruded(bench), Is.EqualTo(25.4f).Within(1e-2f));
    }

    /// <summary>Under M82, M221 scales the amount each printing move extrudes, not the target</summary>
    /// <remarks>
    /// RRF truth: the target is measured in the values the code gives, and the factor is applied to the difference, and
    /// only for a move that also moves an axis (applyM220M221). Seen on the emulation bench: under M82 with M221 S50,
    /// G1 E10 alone extrudes 10 mm, and G1 X10 E20 then G1 X20 E30 extrude 5 mm each
    /// </remarks>
    [Test]
    public async Task UnderM82TheExtrusionFactorScalesTheAmount()
    {
        await using Bench bench = await StartWithToolAsync(Machines.Xye.Homed);
        await bench.Host.ExecuteCodeAsync("M82");
        await bench.Host.ExecuteCodeAsync("M221 S50");

        await MoveAsync(bench, "G1 E10 F600");
        float afterEOnly = Extruded(bench);
        await MoveAsync(bench, "G1 X10 E20");
        float afterFirst = Extruded(bench);
        await MoveAsync(bench, "G1 X20 E30");

        Assert.Multiple(() =>
        {
            Assert.That(afterEOnly, Is.EqualTo(10.0f).Within(1e-2f), "an extruder-only move is not scaled");
            Assert.That(afterFirst, Is.EqualTo(15.0f).Within(1e-2f), "a printing move extrudes half of the 10 to its target");
            Assert.That(Extruded(bench), Is.EqualTo(20.0f).Within(1e-2f), "and so does the next");
        });
    }

    /// <summary>Under M82 with M200, an E target is a volume</summary>
    /// <remarks>
    /// RRF truth: volumetricExtrusionFactors turn mm³ into mm of filament. Seen on the emulation bench: under M82 with
    /// M200 D1.75, G1 E2.405 extrudes 1 mm, the filament's cross section being 2.405 mm²
    /// </remarks>
    [Test]
    [Category("KnownGap")]
    public async Task UnderM82WithM200AnETargetIsAVolume()
    {
        await using Bench bench = await StartWithToolAsync();
        await bench.Host.ExecuteCodeAsync("M82");
        await bench.Host.ExecuteCodeAsync("M200 D1.75");

        await MoveAsync(bench, "G1 E2.405 F600");

        Assert.That(Extruded(bench), Is.EqualTo(1.0f).Within(1e-2f));
    }

    /// <summary>Under M82, a new tool's target counts from the same position as the last tool's</summary>
    /// <remarks>
    /// RRF truth: the virtual extruder position belongs to the motion system, not to the tool. Seen on the emulation bench:
    /// under M82 with tool 0 at E3, after T1 P0, G1 E7 moves tool 1's extruder 4 mm
    /// </remarks>
    [Test]
    public async Task UnderM82ANewToolCountsFromTheSamePosition()
    {
        string twoTools = Invariant(
            $"M584 E{Expansion.Driver(Machines.DriverBoard, Machines.EDriver)}:{Expansion.Driver(Machines.DriverBoard, Machines.ADriver)}\nM92 E{Machines.EStepsPerMm}:{Machines.EStepsPerMm}\nM563 P0 D0\nM563 P1 D1\nT0 P0");
        await using Bench bench = await Bench.StartAsync(Machines.Xye, twoTools);
        await bench.Host.ExecuteCodeAsync("M82");
        await MoveAsync(bench, "G1 E5 F600");
        await MoveAsync(bench, "G1 E3");
        await bench.Host.ExecuteCodeAsync("T1 P0");

        await MoveAsync(bench, "G1 E7");

        Assert.Multiple(() =>
        {
            Assert.That(Extruded(bench, Machines.EDriver), Is.EqualTo(3.0f).Within(1e-2f), "tool 0's extruder stayed at 3");
            Assert.That(Extruded(bench, Machines.ADriver), Is.EqualTo(4.0f).Within(1e-2f), "tool 1's extruder took the 4 from E3 to E7");
        });
    }

    /// <summary>In a job under M82, the extrusion the job reports is the net of the moves, retractions taken off</summary>
    /// <remarks>
    /// RRF truth: rawExtruderTotal adds each move's requested amount, the difference from the last target under M82, and
    /// job.rawExtrusion reports it while the job is printing (PrintMonitor.cpp, IsPrinting). The job waits at its end in a
    /// loop so that it is still printing when the value is read. The emulation bench does not run jobs here, so this rests
    /// on the source
    /// </remarks>
    [Test]
    [Category("KnownGap")]
    public async Task InAJobUnderM82TheReportedExtrusionIsTheNet()
    {
        await using Bench bench = await Bench.With(Machines.Xye, Machines.OneTool, Machines.Xye.Homed, "global hold = true\nglobal at = 0\n")
                                             .WithSd(sd => sd.WriteGCode("job.gcode",
                                                 "M82\nG1 X10 E5 F600\nG1 E3\nG1 X20 E8\nM400\nset global.at = 1\nwhile global.hold && iterations < 100000\n  set global.at = 1\n"))
                                             .StartAsync();

        await bench.Host.ExecuteCodeAsync("M32 \"0:/gcodes/job.gcode\"");
        await bench.Host.WaitForGlobalAsync("at", 1);
        double reported = await bench.Host.SettledNumberAsync(model => model.Job.RawExtrusion, 8.0, 1e-2);
        await bench.Host.ExecuteCodeAsync("set global.hold = false", CodeChannel.Telnet);
        await bench.Host.WaitForModelAsync(model => model.Job.LastFileName, "0:/gcodes/job.gcode", "the job to end");

        Assert.That(reported, Is.EqualTo(8.0).Within(1e-2), "5, less 2, plus 5");
    }

    /// <summary>In a job, extrusion in a macro is left out of the extrusion the job reports</summary>
    /// <remarks>
    /// RRF truth: rawExtruderTotal counts only moves that are not in a macro, as the slicer did not ask for those. Here the
    /// job extrudes 5 mm, calls a macro that extrudes 10, and extrudes 5 more, so it reports 10. The job waits at its end in
    /// a loop so that it is still printing when the value is read. The emulation bench does not run jobs here, so this
    /// rests on the source
    /// </remarks>
    [Test]
    [Category("KnownGap")]
    public async Task InAJobExtrusionInAMacroIsLeftOutOfTheReport()
    {
        await using Bench bench = await Bench.With(Machines.Xye, Machines.OneTool, Machines.Xye.Homed, "global hold = true\nglobal at = 0\n")
                                             .WithSd(sd =>
                                             {
                                                 sd.WriteSys("purge.g", "G1 E10 F600\n");
                                                 sd.WriteGCode("job.gcode",
                                                     "M83\nG1 X10 E5 F600\nM98 P\"purge.g\"\nG1 X20 E5\nM400\nset global.at = 1\nwhile global.hold && iterations < 100000\n  set global.at = 1\n");
                                             })
                                             .StartAsync();

        await bench.Host.ExecuteCodeAsync("M32 \"0:/gcodes/job.gcode\"");
        await bench.Host.WaitForGlobalAsync("at", 1);
        double reported = await bench.Host.SettledNumberAsync(model => model.Job.RawExtrusion, 10.0, 1e-2);
        await bench.Host.ExecuteCodeAsync("set global.hold = false", CodeChannel.Telnet);
        await bench.Host.WaitForModelAsync(model => model.Job.LastFileName, "0:/gcodes/job.gcode", "the job to end");

        Assert.Multiple(() =>
        {
            Assert.That(reported, Is.EqualTo(10.0).Within(1e-2), "the job's 5 and 5, not the macro's 10");
            Assert.That(Extruded(bench), Is.EqualTo(20.0f).Within(1e-2f), "though all 20 mm were extruded");
        });
    }

    /// <summary>An M83 left at the end of a job is the mode the next job starts in</summary>
    /// <remarks>
    /// RRF truth: StartPrinting does not reset drivesRelative, and the job's input keeps its machine state between jobs.
    /// Slicers set the mode at the start of a job. The emulation bench does not run jobs here, so this rests on the source
    /// </remarks>
    [Test]
    public async Task AJobStartsInTheModeTheLastJobLeft()
    {
        await using Bench bench = await Bench.With(Machines.Xye, Machines.OneTool)
                                             .WithSd(sd =>
                                             {
                                                 sd.WriteGCode("first.gcode", "M83\n");
                                                 sd.WriteGCode("second.gcode", "G1 E5 F600\nG1 E5\n");
                                             })
                                             .StartAsync();

        await bench.Host.ExecuteCodeAsync("M32 \"0:/gcodes/first.gcode\"");
        await bench.Host.WaitForModelAsync(model => model.Job.LastFileName, "0:/gcodes/first.gcode", "the first job to end");
        await bench.Host.ExecuteCodeAsync("M32 \"0:/gcodes/second.gcode\"");
        await bench.Host.WaitForModelAsync(model => model.Job.LastFileName, "0:/gcodes/second.gcode", "the second job to end");
        await bench.Host.ExecuteCodeAsync("M400");

        Assert.That(Extruded(bench), Is.EqualTo(10.0f).Within(1e-2f), "the second job's two E5 were relative");
    }
}
