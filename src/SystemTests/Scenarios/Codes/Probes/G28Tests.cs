using System;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using DuetAPI.ObjectModel;
using DuetControlServer.Link;
using DuetControlServer.Link.Protocol.CanMessages;
using DuetControlServer.Link.Protocol.Shared;
using DuetControlServer.Motion;
using NUnit.Framework;
using SystemTests.Scenarios.Codes.Compensation;
using static System.FormattableString;
using static SystemTests.Scenarios.Codes.Probes.ProbeSetup;

namespace SystemTests.Scenarios.Codes.Probes;

/// <summary>G28, homing</summary>
/// <remarks>
/// Partial: RRF's G28 locks only the current motion system and waits for that one alone to stop
/// (LockCurrentMovementSystemAndWaitForStandstill, GCodes2.cpp case 28), and with asynchronous moves only the
/// executing channel homes (BREAK_IF_NOT_EXECUTING). Those scenarios wait for motion system locking (M596) to be
/// done in DSF
/// </remarks>
[TestFixture]
[GCode("G28")]
public class G28Tests : BenchFixture
{
    /// <summary>
    /// G28 X runs homex.g; the G1 H1 move stopped by its endstop homes the axis and sets it to the
    /// endstop's coordinate, which for a low-end endstop is the axis minimum
    /// </summary>
    /// <remarks>
    /// RRF truth: GCodes::DoHome (GCodes.cpp) runs the homing macro; the
    /// waitingForSpecialMoveToComplete state (GCodes4.cpp) intersects the axes being homed with
    /// ms.endstopsTriggered, sets each such axis to AxisMinimum or AxisMaximum by its endstop's
    /// position and calls SetAxisIsHomed, so move.axes[0].homed becomes true and machinePosition the
    /// axis minimum. Which axes triggered comes from the latched stop reports, not from re-reading
    /// the switch: rrf-differences.md section 2
    /// </remarks>
    [Test]
    public async Task G28HomesAxisWhenEndstopStopsTheMove()
    {
        await using Bench bench = await StartBenchAsync(XEndstopLine,
            sd => sd.WriteSys("homex.g", "G91\nG1 H1 X-150 F3000\nG90\n"));

        Task<string> home = bench.Host.ExecuteCodeAsync("G28 X");
        (uint MoveId, (byte Board, byte Driver)[] Drivers) move =
            await WaitForArmedMoveAsync(bench.CanMaster, 0, "the G1 H1 move arriving armed on the endstop");
        Assert.That(move.Drivers, Is.EquivalentTo(new[] { ((byte)1, (byte)0) }),
                    "the homing move arms driver 1.0, which is X");
        StopMove(bench.CanMaster, move);

        string reply = await home;
        Assert.That(reply, Reply.IsEmpty, "G28 X completed without error");
        bool homed = await bench.Host.ReadModelAsync(model => model.Move.Axes[0].Homed);
        double position = await bench.Host.ReadModelAsync(model => model.Move.Axes[0].MachinePosition!.Value);
        Assert.Multiple(() =>
        {
            Assert.That(homed, Is.True,
                        "G28 X sets move.axes[0].homed after the endstop stop (RRF GCodes4.cpp SetAxisIsHomed)");
            Assert.That(position, Is.EqualTo(0.0).Within(1e-3),
                        "a low-end endstop homes X to the axis minimum of M208 (RRF GCodes4.cpp AxisMinimum)");
        });
    }

    /// <summary>
    /// A homing macro that only runs G92 still homes the axis, because G92 marks every axis it sets
    /// as homed
    /// </summary>
    /// <remarks>
    /// RRF truth: GCodes::SetPositions for G92 (GCodes3.cpp) does
    /// axesHomed |= AxesAssumedHomed(axesIncluded) for the axes given, which for a Cartesian machine
    /// is all of them, so move.axes[1].homed is true and G28 Y succeeds without a homing move
    /// </remarks>
    [Test]
    public async Task G28UsingG92MacroMarksAxisHomed()
    {
        await using Bench bench = await StartBenchAsync(prepareSd: sd => sd.WriteSys("homey.g", "G92 Y0\n"));

        string reply = await bench.Host.ExecuteCodeAsync("G28 Y");
        Assert.That(reply, Reply.IsEmpty, "G28 Y completed without error");
        bool homed = await bench.Host.ReadModelAsync(model => model.Move.Axes[1].Homed);
        double position = await bench.Host.ReadModelAsync(model => model.Move.Axes[1].MachinePosition!.Value);
        Assert.Multiple(() =>
        {
            Assert.That(homed, Is.True,
                        "G92 Y0 marks move.axes[1].homed (RRF GCodes3.cpp SetPositions, axesHomed |= AxesAssumedHomed)");
            Assert.That(position, Is.EqualTo(0.0).Within(1e-3),
                        "G92 Y0 sets move.axes[1].machinePosition to 0 (RRF GCodes3.cpp SetPositions)");
        });
    }

    /// <summary>Records which homing macros ran, in order: each appends its letter</summary>
    private const string OrderGlobal = "global order = \"\"";

    /// <summary>A homing macro that appends <paramref name="mark"/> to <c>global.order</c>, then runs <paramref name="body"/></summary>
    private static string Macro(string mark, string body = "") => $"set global.order = global.order ^ \"{mark}\"\n{body}\n";

    /// <summary>X, Y and Z, homed at 0 unless <paramref name="homed"/> is false, with the given homing macros</summary>
    private static Task<Bench> StartAsync(bool homed, Action<VirtualSd> macros, string extra = "")
    {
        ConfigPart[] parts = homed ? [Machines.Xyz, OrderGlobal, extra, Machines.Xyz.Homed] : [Machines.Xyz, OrderGlobal, extra];
        return Bench.With(parts).WithSd(macros).StartAsync();
    }

    private static Task<string> OrderAsync(Bench bench) => bench.Host.ExecuteCodeAsync("echo global.order");

    private static Task<bool[]> HomedAsync(Bench bench) => bench.Host.ReadModelAsync(model => model.Move.Axes.Select(axis => axis.Homed).ToArray());

    /// <summary>G28 with no axes runs homeall.g once, and only homeall.g</summary>
    /// <remarks>
    /// RRF truth: GCodes::DoHome (GCodes.cpp) sets every visible axis to be homed, and
    /// Kinematics::GetHomingFileName returns HomeAllFileName when all of them are. homeall.g homes them
    /// all, so homing2 finds nothing left. Regression: g28-home-all
    /// </remarks>
    [Test]
    public async Task G28WithNoAxesRunsHomeall()
    {
        await using Bench bench = await StartAsync(false, sd =>
        {
            sd.WriteSys("homeall.g", Macro("A", "G92 X0 Y0 Z0"));
            sd.WriteSys("homex.g", Macro("X", "G92 X0"));
        });

        string reply = await bench.Host.ExecuteCodeAsync("G28");

        Assert.Multiple(async () =>
        {
            Assert.That(reply, Reply.IsEmpty);
            Assert.That(await OrderAsync(bench), Reply.IsSuccess("A"), "homeall.g ran once, and no per-axis macro");
            Assert.That(await HomedAsync(bench), Is.All.True);
        });
    }

    /// <summary>G28 naming only a letter no axis has is a G28 with no axes</summary>
    /// <remarks>
    /// RRF truth: GCodes::DoHome (GCodes.cpp) looks only for the letters of existing axes, so W sets none,
    /// and an empty set means every axis. Seen on the emulation bench: G28 W runs homeall.g
    /// </remarks>
    [Test]
    public async Task G28NamingALetterNoAxisHasHomesEverything()
    {
        await using Bench bench = await StartAsync(false, sd => sd.WriteSys("homeall.g", Macro("A", "G92 X0 Y0 Z0")));

        string reply = await bench.Host.ExecuteCodeAsync("G28 W");

        Assert.Multiple(async () =>
        {
            Assert.That(reply, Reply.IsEmpty);
            Assert.That(await OrderAsync(bench), Reply.IsSuccess("A"));
        });
    }

    /// <summary>The axes G28 is to home stop being homed before their macro runs; the others stay homed</summary>
    /// <remarks>
    /// RRF truth: GCodes::DoHome (GCodes.cpp) calls SetAxisNotHomed for each axis named before it starts
    /// the homing states. Seen on the emulation bench: homex.g reads X's and Y's homed flags as "false true"
    /// </remarks>
    [Test]
    public async Task G28UnhomesTheAxesItNamesBeforeTheirMacroRuns()
    {
        await using Bench bench = await StartAsync(true, sd => sd.WriteSys("homex.g", "set global.order = move.axes[0].homed ^ \" \" ^ move.axes[1].homed\nG92 X0\n"));

        string reply = await bench.Host.ExecuteCodeAsync("G28 X");

        Assert.Multiple(async () =>
        {
            Assert.That(reply, Reply.IsEmpty);
            Assert.That(await OrderAsync(bench), Reply.IsSuccess("false true"), "X is no longer homed while homex.g runs, and Y still is");
        });
    }

    /// <summary>G28 with no axes unhomes every axis before homeall.g runs</summary>
    /// <remarks>
    /// RRF truth: GCodes::DoHome (GCodes.cpp) calls SetAllAxesNotHomed when no axis is named. Seen on the
    /// emulation bench: homeall.g reads the homed flags as "false false false"
    /// </remarks>
    [Test]
    public async Task G28WithNoAxesUnhomesEveryAxisFirst()
    {
        await using Bench bench = await StartAsync(true, sd =>
            sd.WriteSys("homeall.g", "set global.order = move.axes[0].homed ^ \" \" ^ move.axes[1].homed ^ \" \" ^ move.axes[2].homed\nG92 X0 Y0 Z0\n"));

        string reply = await bench.Host.ExecuteCodeAsync("G28");

        Assert.Multiple(async () =>
        {
            Assert.That(reply, Reply.IsEmpty);
            Assert.That(await OrderAsync(bench), Reply.IsSuccess("false false false"));
        });
    }

    /// <summary>Several axes are homed lowest first, whatever order G28 names them in</summary>
    /// <remarks>
    /// RRF truth: Kinematics::GetHomingFileName returns the macro of the lowest axis still to be homed,
    /// and homing2 (GCodes4.cpp) loops back to homing1 until none are left. Regression: g28-home-multiple-axes
    /// pins the order with G28 Y X
    /// </remarks>
    [Test]
    public async Task G28HomesSeveralAxesLowestFirst()
    {
        await using Bench bench = await StartAsync(false, sd =>
        {
            sd.WriteSys("homex.g", Macro("X", "G92 X0"));
            sd.WriteSys("homey.g", Macro("Y", "G92 Y0"));
        });

        string reply = await bench.Host.ExecuteCodeAsync("G28 Y X");

        Assert.Multiple(async () =>
        {
            Assert.That(reply, Reply.IsEmpty);
            Assert.That(await OrderAsync(bench), Reply.IsSuccess("XY"));
            Assert.That(await HomedAsync(bench), Is.EqualTo(new[] { true, true, false }));
        });
    }

    /// <summary>A macro that homes more axes than it was run for saves G28 running their macros</summary>
    /// <remarks>
    /// RRF truth: homing2 (GCodes4.cpp) takes every axis that is now homed off the axes still to home,
    /// so homey.g is never looked up once homex.g has homed Y too
    /// </remarks>
    [Test]
    public async Task AMacroThatHomesMoreAxesSkipsTheirMacros()
    {
        await using Bench bench = await StartAsync(false, sd =>
        {
            sd.WriteSys("homex.g", Macro("X", "G92 X0 Y0"));
            sd.WriteSys("homey.g", Macro("Y", "G92 Y0"));
        });

        string reply = await bench.Host.ExecuteCodeAsync("G28 X Y");

        Assert.Multiple(async () =>
        {
            Assert.That(reply, Reply.IsEmpty);
            Assert.That(await OrderAsync(bench), Reply.IsSuccess("X"), "homey.g did not run");
        });
    }

    /// <summary>A macro that homes nothing fails G28, which then homes none of the axes still to come</summary>
    /// <remarks>
    /// RRF truth: homing2 (GCodes4.cpp) answers "Failed to home axes " and the axes still to be homed when
    /// the last macro homed none of them, and ends G28 there. DSF's wording brackets the axes. Regression:
    /// g28-home-multiple-axes, whose homex.g ends without its endstop, replies "Failed to home axes XY"
    /// </remarks>
    [Test]
    public async Task AMacroThatHomesNothingFailsTheRest()
    {
        await using Bench bench = await StartAsync(false, sd =>
        {
            sd.WriteSys("homex.g", Macro("X"));
            sd.WriteSys("homey.g", Macro("Y", "G92 Y0"));
        });

        string reply = await bench.Host.ExecuteCodeAsync("G28 Y X");

        Assert.Multiple(async () =>
        {
            Assert.That(reply, Reply.IsError("Failed to home axes", "XY"));
            Assert.That(await OrderAsync(bench), Reply.IsSuccess("X"), "homey.g never ran");
            Assert.That(await HomedAsync(bench), Is.All.False);
        });
    }

    /// <summary>A missing homing macro is an error, and the axis is left unhomed</summary>
    /// <remarks>
    /// RRF truth: homing1 (GCodes4.cpp) answers "Homing file %s not found" when DoFileMacro finds no file.
    /// Regression: g28-error-no-homing-file, where move.axes[2].homed goes from true to false
    /// </remarks>
    [Test]
    public async Task AMissingHomingMacroIsAnError()
    {
        await using Bench bench = await StartAsync(true, _ => { });

        string reply = await bench.Host.ExecuteCodeAsync("G28 Z");

        Assert.Multiple(async () =>
        {
            Assert.That(reply, Reply.IsError("Homing file homez.g not found"));
            Assert.That(await HomedAsync(bench), Is.EqualTo(new[] { true, true, false }));
        });
    }

    /// <summary>G28 with no axes needs homeall.g, and does not fall back to the per-axis macros</summary>
    /// <remarks>
    /// RRF truth: Kinematics::GetHomingFileName names homeall.g whenever every axis is to be homed, and
    /// homing1 (GCodes4.cpp) fails when it is missing. Seen on the emulation bench: "Homing file homeall.g
    /// not found", with homex.g on the card and every axis left unhomed
    /// </remarks>
    [Test]
    public async Task G28WithNoAxesAndNoHomeallIsAnError()
    {
        await using Bench bench = await StartAsync(true, sd => sd.WriteSys("homex.g", Macro("X", "G92 X0")));

        string reply = await bench.Host.ExecuteCodeAsync("G28");

        Assert.Multiple(async () =>
        {
            Assert.That(reply, Reply.IsError("Homing file homeall.g not found"));
            Assert.That(await OrderAsync(bench), Reply.IsSuccess(""), "homex.g did not run");
            Assert.That(await HomedAsync(bench), Is.All.False);
        });
    }

    /// <summary>G28 inside a homing macro is refused, and the macro carries on</summary>
    /// <remarks>
    /// RRF truth: GCodes::DoHome (GCodes.cpp) answers "G28 may not be used within a homing file" while
    /// toBeHomed is not empty. Seen on the emulation bench: the macro goes on to home Y, X is not touched,
    /// and G28 Y replies with the error
    /// </remarks>
    [Test]
    [Category("KnownGap")]
    public async Task G28InsideAHomingMacroIsRefused()
    {
        await using Bench bench = await StartAsync(true, sd => sd.WriteSys("homey.g", "G28 X\n" + Macro("Y", "G92 Y0")));

        string reply = await bench.Host.ExecuteCodeAsync("G28 Y");

        Assert.Multiple(async () =>
        {
            Assert.That(reply, Reply.IsError("G28 may not be used within a homing file"));
            Assert.That(await OrderAsync(bench), Reply.IsSuccess("Y"));
            Assert.That(await HomedAsync(bench), Is.EqualTo(new[] { true, true, true }));
        });
    }

    /// <summary>Z homed by the probe waits for X and Y, which have to put the probe over the bed</summary>
    /// <remarks>
    /// RRF truth: with no Z endstop EndstopsManager::HomingZWithProbe is true, and
    /// Kinematics::GetHomingFileName returns AxesToHomeBeforeProbing (X and Y) less the homed axes;
    /// homing1 (GCodes4.cpp) answers "Must home axes [XY] before homing [Z]". Seen on the emulation bench,
    /// with homez.g not run
    /// </remarks>
    [Test]
    public async Task ZWithTheProbeNeedsXAndYHomedFirst()
    {
        await using Bench bench = await StartAsync(false, sd => sd.WriteSys("homez.g", Macro("Z", "G92 Z0")));

        string reply = await bench.Host.ExecuteCodeAsync("G28 Z");

        Assert.Multiple(async () =>
        {
            Assert.That(reply, Reply.IsError("Must home axes [XY] before homing [Z]"));
            Assert.That(await OrderAsync(bench), Reply.IsSuccess(""));
        });
    }

    /// <summary>G28 X Z homes X, then stops at Z because Y is still not homed</summary>
    /// <remarks>
    /// RRF truth: the lowest axis comes first, so homex.g runs; Z is then held back until X and Y are both
    /// homed, and homing1 (GCodes4.cpp) answers "Must home axes [Y] before homing [Z]". Seen on the
    /// emulation bench, with X left homed
    /// </remarks>
    [Test]
    public async Task ZWithTheProbeIsHeldBackUntilYIsHomed()
    {
        await using Bench bench = await StartAsync(false, sd =>
        {
            sd.WriteSys("homex.g", Macro("X", "G92 X0"));
            sd.WriteSys("homez.g", Macro("Z", "G92 Z0"));
        });

        string reply = await bench.Host.ExecuteCodeAsync("G28 X Z");

        Assert.Multiple(async () =>
        {
            Assert.That(reply, Reply.IsError("Must home axes [Y] before homing [Z]"));
            Assert.That(await OrderAsync(bench), Reply.IsSuccess("X"));
            Assert.That(await HomedAsync(bench), Is.EqualTo(new[] { true, false, false }));
        });
    }

    /// <summary>Z with an endstop of its own is homed whether or not X and Y are</summary>
    /// <remarks>
    /// RRF truth: EndstopsManager::HomingZWithProbe is false for a switch, so Kinematics::GetHomingFileName
    /// does not hold Z back. Seen on the emulation bench
    /// </remarks>
    [Test]
    public async Task ZWithASwitchIsHomedWithoutXAndY()
    {
        await using Bench bench = await StartAsync(false, sd => sd.WriteSys("homez.g", Macro("Z", "G92 Z0")),
                                                   $"M574 Z1 S1 P\"{Expansion.GpioIn(Machines.DriverBoard, 2)}\"");

        string reply = await bench.Host.ExecuteCodeAsync("G28 Z");

        Assert.Multiple(async () =>
        {
            Assert.That(reply, Reply.IsEmpty);
            Assert.That(await OrderAsync(bench), Reply.IsSuccess("Z"));
            Assert.That(await HomedAsync(bench), Is.EqualTo(new[] { false, false, true }));
        });
    }

    /// <summary>G28 with no axes homes only the visible ones, so homeall.g is enough on a machine with a hidden axis</summary>
    /// <remarks>
    /// RRF truth: GCodes::DoHome (GCodes.cpp) sets toBeHomed to the lowest numVisibleAxes, so a hidden axis
    /// is neither asked for nor waited for. Seen on the emulation bench with U hidden by M584 P3: G28 runs
    /// homeall.g alone and succeeds, and U stays unhomed
    /// </remarks>
    [Test]
    [Category("KnownGap")]
    public async Task G28WithNoAxesLeavesAHiddenAxisAlone()
    {
        string hiddenU = $"M584 U{Expansion.Driver(Machines.DriverBoard, Machines.EDriver)} P3\nM92 U80";
        await using Bench bench = await StartAsync(true, sd => sd.WriteSys("homeall.g", Macro("A", "G92 X0 Y0 Z0")), hiddenU);

        string reply = await bench.Host.ExecuteCodeAsync("G28");

        Assert.Multiple(async () =>
        {
            Assert.That(reply, Reply.IsEmpty);
            Assert.That(await OrderAsync(bench), Reply.IsSuccess("A"), "homeall.g ran once and no macro for U was looked for");
            Assert.That(await HomedAsync(bench), Is.EqualTo(new[] { true, true, true, false }));
        });
    }

    /// <summary>G28 naming a hidden axis runs that axis' own macro, and needs no other axis homed first</summary>
    /// <remarks>
    /// RepRapFirmware takes the letter of a hidden axis in G28
    /// (<see href="https://github.com/Duet3D/RepRapFirmware/blob/25ec27aec3420b730b2f558aa0564a40247503d2/src/GCodes/GCodes.cpp#L3741">DoHome</see>),
    /// but looks for its macro only among the visible axes
    /// (<see href="https://github.com/Duet3D/RepRapFirmware/blob/25ec27aec3420b730b2f558aa0564a40247503d2/src/Movement/Kinematics/Kinematics.cpp#L190">GetHomingFileName</see>).
    /// It finds none, so with X and Y unhomed it answers "Must home axes [XY] before homing [U]", and with them homed
    /// "Homing file  not found" with an empty name
    /// (<see href="https://github.com/Duet3D/RepRapFirmware/blob/25ec27aec3420b730b2f558aa0564a40247503d2/src/GCodes/GCodes4.cpp#L385">homing1</see>).
    /// Both were seen on the emulation bench with U hidden by M584 P3, and on a machine running 3.6.3 with a hidden A.
    /// That is a RepRapFirmware bug: the axis can be named but never homed. DSF runs home&lt;letter&gt;.g for it, as for
    /// a visible axis (rrf-differences.md section 2.5)
    /// </remarks>
    [Test]
    [RrfDifference]
    public async Task G28NamingAHiddenAxisRunsItsMacro()
    {
        string hiddenU = $"""
            M584 U{Expansion.Driver(Machines.DriverBoard, Machines.EDriver)} P3
            M92 U80
            M208 U0:100
            M574 U1 S1 P"{Expansion.GpioIn(Machines.DriverBoard, 2)}"
            """;
        await using Bench bench = await StartAsync(false, sd => sd.WriteSys("homeu.g", Macro("U", "G91\nG1 H1 U-150 F3000\nG90")), hiddenU);

        Task<string> home = bench.Host.ExecuteCodeAsync("G28 U");
        (uint MoveId, (byte Board, byte Driver)[] Drivers) move =
            await WaitForArmedMoveAsync(bench.CanMaster, 0, "homeu.g's G1 H1 move arriving armed on U's endstop");
        StopMove(bench.CanMaster, move);
        string reply = await home;

        Assert.Multiple(async () =>
        {
            Assert.That(reply, Reply.IsEmpty);
            Assert.That(await OrderAsync(bench), Reply.IsSuccess("U"), "homeu.g ran, with X and Y not homed");
            Assert.That(await HomedAsync(bench), Is.EqualTo(new[] { false, false, false, true }));
        });
    }

    /// <summary>A lower case axis letter has its macro named with an apostrophe</summary>
    /// <remarks>
    /// RRF truth: Kinematics::GetHomingFileName writes a lower case letter as an apostrophe and the letter. Seen on
    /// the emulation bench: G28 'a runs home'a.g, not homea.g, and homes the axis
    /// </remarks>
    [Test]
    public async Task ALowerCaseAxisRunsItsQuotedMacro()
    {
        string lowerA = $"M584 'a{Expansion.Driver(Machines.DriverBoard, Machines.EDriver)}\nM92 'a80";
        await using Bench bench = await StartAsync(true, sd =>
        {
            sd.WriteSys("home'a.g", Macro("quoted", "G92 'a0"));
            sd.WriteSys("homea.g", Macro("plain", "G92 'a0"));
        }, lowerA);

        string reply = await bench.Host.ExecuteCodeAsync("G28 'a");

        Assert.Multiple(async () =>
        {
            Assert.That(reply, Reply.IsEmpty);
            Assert.That(await OrderAsync(bench), Reply.IsSuccess("quoted"));
            Assert.That((await HomedAsync(bench))[3], Is.True);
        });
    }

    /// <summary>G28 while simulating leaves the axes homed, during the simulation and after it</summary>
    /// <remarks>
    /// RRF truth: SetAxisNotHomed and SetAllAxesNotHomed (GCodes.cpp) change nothing while simulating. Seen on the
    /// emulation bench: after "M37 S1" and "G28 X", X is still homed, and still is after "M37 S0"
    /// </remarks>
    [Test]
    public async Task G28WhileSimulatingLeavesTheAxesHomed()
    {
        await using Bench bench = await StartAsync(true, sd => sd.WriteSys("homex.g", Macro("X", "G92 X0")));

        await bench.Host.ExecuteCodeAsync("M37 S1");
        string reply = await bench.Host.ExecuteCodeAsync("G28 X");
        bool whileSimulating = (await HomedAsync(bench))[0];
        await bench.Host.ExecuteCodeAsync("M37 S0");
        bool afterwards = (await HomedAsync(bench))[0];

        Assert.Multiple(() =>
        {
            Assert.That(reply, Reply.IsEmpty);
            Assert.That(whileSimulating, Is.True, "X stays homed while simulating");
            Assert.That(afterwards, Is.True, "and once the simulation has ended");
        });
    }

    /// <summary>A homing macro that aborts fails G28 and leaves its axis unhomed, and the next G28 runs normally</summary>
    /// <remarks>
    /// RRF truth: abandoning the homing states clears toBeHomed
    /// (<see href="https://github.com/Duet3D/RepRapFirmware/blob/25ec27aec3420b730b2f558aa0564a40247503d2/src/GCodes/GCodes4.cpp#L2039">GCodes4.cpp</see>),
    /// so the next G28 is not taken for one inside a homing file. Seen on the emulation bench: G28 Z with a homez.g
    /// that aborts fails, Z stays unhomed, and G28 Y then homes Y
    /// </remarks>
    [Test]
    public async Task AHomingMacroThatAbortsFailsG28AndTheNextOneRuns()
    {
        await using Bench bench = await StartAsync(true, sd =>
        {
            sd.WriteSys("homez.g", Macro("Z", "abort \"stopped homing\""));
            sd.WriteSys("homey.g", Macro("Y", "G92 Y0"));
        });

        string aborted = await bench.Host.ExecuteCodeAsync("G28 Z");
        bool[] afterAbort = await HomedAsync(bench);
        string next = await bench.Host.ExecuteCodeAsync("G28 Y");

        Assert.Multiple(async () =>
        {
            Assert.That(aborted, Reply.IsError(), "G28 fails; the abort's own message is macro output, which goes where macro output goes");
            Assert.That(afterAbort[2], Is.False, "Z is left unhomed");
            Assert.That(next, Reply.IsEmpty, "the next G28 runs");
            Assert.That(await OrderAsync(bench), Reply.IsSuccess("ZY"));
        });
    }

    /// <summary>
    /// X, Y and Z with a Z switch and a probe, and <see cref="XyzSetup.HeightMapCsv"/> on the card, with Z's datum set by a
    /// G30 the probe triggers
    /// </summary>
    private static async Task<Bench> StartProbedAsync(Action<VirtualSd> macros)
    {
        string probeAndSwitch = Invariant($"""
            {ProbeLine} F300
            G31 K0 Z1.5 P500
            M574 Z1 S1 P"{Expansion.GpioIn(Machines.DriverBoard, 2)}"
            """);
        Bench bench = await Bench.With(Machines.Xyz, OrderGlobal, probeAndSwitch)
                                 .WithSd(sd =>
                                 {
                                     sd.WriteSys("heightmap.csv", XyzSetup.HeightMapCsv);
                                     macros(sd);
                                 })
                                 .StartAsync();
        try
        {
            await bench.Host.ExecuteCodeAsync("G92 X0 Y0");
            Task<string> probing = bench.Host.ExecuteCodeAsync("G30");
            var dive = await WaitForArmedMoveAsync(bench.CanMaster, 0, "the probing move arriving armed on the probe");
            bench.CanMaster.InjectInputChange(Machines.DriverBoard, RemoteProbes.HandleFor(0), active: true);
            StopMove(bench.CanMaster, dive);
            Assert.That(await probing, Reply.IsEmpty, "G30 sets Z's datum by probing");
            bench.CanMaster.InjectInputChange(Machines.DriverBoard, RemoteProbes.HandleFor(0), active: false);
            return bench;
        }
        catch
        {
            await bench.DisposeAsync();
            throw;
        }
    }

    /// <summary>Homing Z replaces the datum the probe set, so loading a height map afterwards warns</summary>
    /// <remarks>
    /// RRF truth: SetAxisNotHomed (GCodes.cpp) clears zDatumSetByProbing for Z, and homing Z on its switch does not set it
    /// again; GCodes6.cpp LoadHeightMap, which M375 calls, warns when it is clear and a probe is configured
    /// </remarks>
    [Test]
    [Category("KnownGap")]
    public async Task HomingZReplacesTheProbedDatum()
    {
        await using Bench bench = await StartProbedAsync(sd => sd.WriteSys("homez.g", "G91\nG1 H1 Z-200 F600\nG90\n"));

        Task<string> home = bench.Host.ExecuteCodeAsync("G28 Z");
        var move = await WaitForArmedMoveAsync(bench.CanMaster, 1, "homez.g's G1 H1 move arriving armed on Z's switch");
        StopMove(bench.CanMaster, move);
        Assert.That(await home, Reply.IsEmpty, "G28 Z homed Z on its switch");

        Assert.That(await bench.Host.ExecuteCodeAsync("M375"), Reply.IsWarning("Z=0 datum was not determined by probing"));
    }

    /// <summary>Homing another axis keeps the datum the probe set, so loading a height map afterwards does not warn</summary>
    /// <remarks>RRF truth: SetAxisNotHomed (GCodes.cpp) clears zDatumSetByProbing only for Z</remarks>
    [Test]
    public async Task HomingXKeepsTheProbedDatum()
    {
        await using Bench bench = await StartProbedAsync(sd => sd.WriteSys("homex.g", "G92 X0\n"));

        Assert.That(await bench.Host.ExecuteCodeAsync("G28 X"), Reply.IsEmpty);

        Assert.That(await bench.Host.ExecuteCodeAsync("M375"), Reply.IsSuccess(), "M375 loads the map without a warning");
    }

    /// <summary>Every homing macro the kinematics tests use but <paramref name="except"/>, each recording its name in global.order</summary>
    private static void KinematicsMacros(VirtualSd sd, string except)
    {
        foreach (string name in new[] { "all", "x", "y", "z", "delta", "proximal", "distal", "radius", "bed", "5barscara" })
        {
            if (name != except)
            {
                sd.WriteSys($"home{name}.g", Macro($"[{name}]"));
            }
        }
    }

    /// <summary>Every homing macro the kinematics tests use</summary>
    private static void KinematicsMacros(VirtualSd sd) => KinematicsMacros(sd, string.Empty);

    /// <summary>A linear delta (M665) and a rotary delta (M669 K10) home X, Y or Z, and everything, with homedelta.g</summary>
    /// <remarks>
    /// RRF truth: LinearDeltaKinematics::GetHomingFileName and RotaryDeltaKinematics::GetHomingFileName name homedelta.g
    /// whenever X, Y or Z is to be homed, before the default would choose homeall.g. Seen on the emulation bench: G28 X,
    /// G28 Y, G28 Z and G28 all run homedelta.g on both
    /// </remarks>
    [TestCase("M665 L300 R150 B120 H350", "G28 X")]
    [TestCase("M665 L300 R150 B120 H350", "G28 Y")]
    [TestCase("M665 L300 R150 B120 H350", "G28 Z")]
    [TestCase("M665 L300 R150 B120 H350", "G28")]
    [TestCase("M669 K10", "G28 X")]
    [TestCase("M669 K10", "G28 Y")]
    [TestCase("M669 K10", "G28 Z")]
    [TestCase("M669 K10", "G28")]
    public async Task ADeltaHomesWithHomedelta(string kinematics, string code)
    {
        await using Bench bench = await StartAsync(false, KinematicsMacros, kinematics);

        await bench.Host.ExecuteCodeAsync(code);

        Assert.That(await OrderAsync(bench), Reply.IsSuccess("[delta]"));
    }

    /// <summary>A SCARA homes X with homeproximal.g and Y with homedistal.g, and everything with homeall.g</summary>
    /// <remarks>
    /// RRF truth: ScaraKinematics::GetHomingFileName renames homex.g and homey.g to the arms' macros. Seen on the
    /// emulation bench
    /// </remarks>
    [TestCase("G28 X", "[proximal]")]
    [TestCase("G28 Y", "[distal]")]
    [TestCase("G28", "[all]")]
    public async Task AScaraHomesItsArmsWithTheirOwnMacros(string code, string ran)
    {
        await using Bench bench = await StartAsync(false, KinematicsMacros, Scara);

        await bench.Host.ExecuteCodeAsync(code);

        Assert.That(await OrderAsync(bench), Reply.IsSuccess(ran));
    }

    /// <summary>A SCARA arm with no macro of its own is homed with homeall.g</summary>
    /// <remarks>
    /// RRF truth: ScaraKinematics::GetHomingFileName falls back to homeall.g when the arm's macro does not exist, since
    /// some SCARAs cannot home one arm alone. Seen on the emulation bench with homeproximal.g deleted
    /// </remarks>
    [Test]
    [Category("KnownGap")]
    public async Task AScaraArmWithoutItsMacroIsHomedWithHomeall()
    {
        await using Bench bench = await StartAsync(false, sd => KinematicsMacros(sd, "proximal"), Scara);

        await bench.Host.ExecuteCodeAsync("G28 X");

        Assert.That(await OrderAsync(bench), Reply.IsSuccess("[all]"));
    }

    /// <summary>The SCARA of the regression references and M669Tests</summary>
    private const string Scara = "M669 K4 P300 D250 A-90:90 B-135:135 C0:0:0 S100 X300 Y0";

    /// <summary>Four axes and a Hangprinter with RepRapFirmware's default anchors</summary>
    private static readonly string Hangprinter = $"M584 U{Expansion.Driver(Machines.DriverBoard, Machines.EDriver)}\nM92 U80\nM669 K6";

    /// <summary>A Hangprinter homes a single axis with homeall.g</summary>
    /// <remarks>
    /// RRF truth: HangprinterKinematics::GetHomingFileName always names homeall.g. Seen on the emulation bench with four
    /// axes: G28 X, G28 Y and G28 Z each run homeall.g
    /// </remarks>
    [TestCase("G28 X")]
    [TestCase("G28 Y")]
    [TestCase("G28 Z")]
    [Category("KnownGap")]
    public async Task AHangprinterHomesAnAxisWithHomeall(string code)
    {
        await using Bench bench = await StartAsync(false, KinematicsMacros, Hangprinter);

        await bench.Host.ExecuteCodeAsync(code);

        Assert.That(await OrderAsync(bench), Reply.IsSuccess("[all]"));
    }

    /// <summary>A Hangprinter homes everything with homeall.g</summary>
    /// <remarks>RRF truth: HangprinterKinematics::GetHomingFileName always names homeall.g. Seen on the emulation bench</remarks>
    [Test]
    public async Task AHangprinterHomesEverythingWithHomeall()
    {
        await using Bench bench = await StartAsync(false, KinematicsMacros, Hangprinter);

        await bench.Host.ExecuteCodeAsync("G28");

        Assert.That(await OrderAsync(bench), Reply.IsSuccess("[all]"));
    }

    /// <summary>A five-bar SCARA homes X or Y, and everything, with home5barscara.g</summary>
    /// <remarks>
    /// RRF truth: FiveBarScaraKinematics::GetHomingFileName names home5barscara.g for the arms: they can only be homed one
    /// way. Seen on the emulation bench: G28 X, G28 Y and G28 all run it, while G28 Z, with the probe as its endstop,
    /// answers that X and Y must be homed first, as on a Cartesian machine
    /// </remarks>
    [TestCase("G28 X")]
    [TestCase("G28 Y")]
    [TestCase("G28")]
    public async Task AFiveBarScaraHomesWithItsOwnMacro(string code)
    {
        await using Bench bench = await StartAsync(false, KinematicsMacros, "M669 K9 X-25:25 Y0:0 P100:100 D100:100");

        await bench.Host.ExecuteCodeAsync(code);

        Assert.That(await OrderAsync(bench), Reply.IsSuccess("[5barscara]"));
    }

    /// <summary>The polar machine of M669Tests</summary>
    private const string Polar = "M669 K7 A400 F600 H50 R30:150 S100 T0.2";

    /// <summary>A polar machine homes X, the radius arm, with homex.g, not homeradius.g</summary>
    /// <remarks>
    /// RRF truth: RepRapFirmware 15406eb0f (issue #1355) removed PolarKinematics::GetHomingFileName, so the default
    /// Kinematics::GetHomingFileName names homex.g. Seen on the emulation bench running that commit (DECISIONS.md entry 22)
    /// </remarks>
    [Test]
    [Category("KnownGap")]
    public async Task APolarMachineHomesTheRadiusWithHomex()
    {
        await using Bench bench = await StartAsync(false, KinematicsMacros, Polar);

        await bench.Host.ExecuteCodeAsync("G28 X");

        Assert.That(await OrderAsync(bench), Reply.IsSuccess("[x]"));
    }

    /// <summary>A polar machine homes Y, the turntable, with homey.g, not homebed.g</summary>
    /// <remarks>
    /// RRF truth: RepRapFirmware 15406eb0f (issue #1355) removed PolarKinematics::GetHomingFileName, so the default
    /// Kinematics::GetHomingFileName names homey.g. Seen on the emulation bench running that commit (DECISIONS.md entry 22)
    /// </remarks>
    [Test]
    public async Task APolarMachineHomesTheTurntableWithHomey()
    {
        await using Bench bench = await StartAsync(false, KinematicsMacros, Polar);

        await bench.Host.ExecuteCodeAsync("G28 Y");

        Assert.That(await OrderAsync(bench), Reply.IsSuccess("[y]"));
    }

    /// <summary>A polar machine homes everything with homeall.g</summary>
    /// <remarks>RRF truth: the default Kinematics::GetHomingFileName names homeall.g for every axis. Seen on the emulation bench</remarks>
    [Test]
    public async Task APolarMachineHomesEverythingWithHomeall()
    {
        await using Bench bench = await StartAsync(false, KinematicsMacros, Polar);

        await bench.Host.ExecuteCodeAsync("G28");

        Assert.That(await OrderAsync(bench), Reply.IsSuccess("[all]"));
    }

    /// <summary>G28 from the console is refused while a feed hold is active, and homes once the hold is released</summary>
    /// <remarks>
    /// RRF truth: GCodes2.cpp case 28 calls CheckMovementNotHeld (GCodes3.cpp), which refuses a code that is neither from
    /// a file nor in a macro with "Movement is not allowed while a feed hold is active"; RepRapFirmware e7e30e13f (#745)
    /// added it with M25.1. Seen on the emulation bench running 15406eb0f: after M25.1, G28 X answers that and homex.g
    /// does not run; after M24, G28 X runs homex.g and homes X
    /// </remarks>
    [Test]
    [Category("KnownGap")]
    public async Task G28IsRefusedWhileAFeedHoldIsActive()
    {
        await using Bench bench = await StartAsync(false, sd => sd.WriteSys("homex.g", Macro("X", "G92 X0")));

        string hold = await bench.Host.ExecuteCodeAsync("M25.1");
        string held = await bench.Host.ExecuteCodeAsync("G28 X");
        string orderWhileHeld = await OrderAsync(bench);
        string release = await bench.Host.ExecuteCodeAsync("M24");
        string released = await bench.Host.ExecuteCodeAsync("G28 X");

        Assert.Multiple(async () =>
        {
            Assert.That(hold, Reply.IsEmpty, "M25.1 holds the motion");
            Assert.That(held, Reply.IsError("Movement is not allowed while a feed hold is active"));
            Assert.That(orderWhileHeld, Reply.IsSuccess(""), "homex.g did not run");
            Assert.That(release, Reply.IsEmpty, "M24 releases the hold");
            Assert.That(released, Reply.IsEmpty);
            Assert.That(await OrderAsync(bench), Reply.IsSuccess("X"));
            Assert.That(await HomedAsync(bench), Is.EqualTo(new[] { true, false, false }));
        });
    }

    /// <summary>G28 waits for the moves already queued to finish before it homes anything</summary>
    /// <remarks>RRF truth: GCodes2.cpp case 28 calls LockCurrentMovementSystemAndWaitForStandstill before DoHome</remarks>
    [Test]
    public async Task G28WaitsForStandstill()
    {
        using SteppedTimeline timeline = new();
        await using Bench bench = await Bench.With(Machines.Xyz, OrderGlobal, Machines.Xyz.Homed)
                                             .WithSd(sd => sd.WriteSys("homey.g", Macro("Y", "G92 Y0")))
                                             .SteppedBy(timeline).StartAsync();

        (bool answeredWhileMoving, string reply) = await bench.RunWhileAMoveIsQueuedAsync(timeline, "G28 Y");

        Assert.Multiple(() =>
        {
            Assert.That(answeredWhileMoving, Is.False, "G28 waited for the queued X move");
            Assert.That(reply, Reply.IsEmpty);
        });
    }

    /// <summary>Homing Z drops the Z hop of a retracted tool, so G11 afterwards does not lower Z</summary>
    /// <remarks>
    /// RRF truth: SetAxisNotHomed (GCodes.cpp) calls Tool::CheckZHopsValid, which sets actualZHop to 0 for
    /// every tool whose Z axis is not homed. Seen on the emulation bench: after G10 with M207 Z1 the head is
    /// at Z1, and after G28 Z and G11 it is still at Z0
    /// </remarks>
    [Test]
    [Category("KnownGap")]
    public async Task HomingZDropsTheZHopOfARetractedTool()
    {
        await using Bench bench = await Bench.With(Machines.Xyze, Machines.OneTool, "M207 S1 F1200 Z1", Machines.Xyze.Homed)
                                             .WithSd(sd => sd.WriteSys("homez.g", "G92 Z0\n"))
                                             .StartAsync();
        await bench.Host.ExecuteCodeAsync("G10");
        await bench.Host.ExecuteCodeAsync("M400");
        double hopped = await bench.Host.ReadModelAsync(model => model.Move.Axes[2].MachinePosition!.Value);
        Assert.That(hopped, Is.EqualTo(1.0).Within(1e-3), "G10 lifted Z by the hop");

        string reply = await bench.Host.ExecuteCodeAsync("G28 Z");
        float zHop = await bench.Host.ReadModelAsync(model => model.Tools[0]!.Retraction.ActualZHop);
        await bench.Host.ExecuteCodeAsync("G11");
        await bench.Host.ExecuteCodeAsync("M400");
        double z = await bench.Host.ReadModelAsync(model => model.Move.Axes[2].MachinePosition!.Value);

        Assert.Multiple(() =>
        {
            Assert.That(reply, Reply.IsEmpty);
            Assert.That(zHop, Is.Zero, "the hop is dropped once Z is unhomed");
            Assert.That(z, Is.EqualTo(0.0).Within(1e-3), "G11 has no hop to take off");
        });
    }

    /// <summary>
    /// A tool that hops on U keeps its hop when Z is homed and drops it when U is homed, so G11 then leaves U lifted
    /// </summary>
    /// <remarks>
    /// RRF truth: M563 Z names the axes a tool hops on (GCodes.cpp ManageTool), and Tool::CheckZHopsValid (Tool.cpp),
    /// called by SetAxisNotHomed, zeroes actualZHop only when one of those axes is not homed. Seen on the emulation
    /// bench with "M563 P0 D0 Z3" and "M207 S1 F1200 Z1": G10 lifts U to 1 and leaves Z at 0; after G28 Z, G11 lowers
    /// U to 0; after G10 and G28 U, G11 leaves U at 1
    /// </remarks>
    [Test]
    [Category("KnownGap")]
    public async Task AToolThatHopsOnUDropsItsHopOnlyWhenUIsHomed()
    {
        await using Bench bench = await Bench.With(Machines.Xyze, $"M584 U{Expansion.Driver(Machines.DriverBoard, 4)}", "M563 P0 D0 Z3\nT0",
                                                   "M207 S1 F1200 Z1", Machines.Xyze.Homed)
                                             .WithSd(sd =>
                                             {
                                                 sd.WriteSys("homez.g", "G92 Z0\n");
                                                 sd.WriteSys("homeu.g", "G92 U0\n");
                                             })
                                             .StartAsync();

        async Task<(double Z, double U)> RunAsync(params string[] codes)
        {
            foreach (string code in codes)
            {
                await bench.Host.ExecuteCodeAsync(code);
            }
            await bench.Host.ExecuteCodeAsync("M400");
            return await bench.Host.ReadModelAsync(model => (model.Move.Axes[2].MachinePosition!.Value, model.Move.Axes[3].MachinePosition!.Value));
        }

        (double Z, double U) lifted = await RunAsync("G10");
        (double Z, double U) afterZ = await RunAsync("G28 Z", "G11");
        (double Z, double U) afterU = await RunAsync("G10", "G28 U", "G11");

        Assert.Multiple(() =>
        {
            Assert.That(lifted.Z, Is.EqualTo(0.0).Within(1e-3), "G10 leaves Z alone");
            Assert.That(lifted.U, Is.EqualTo(1.0).Within(1e-3), "G10 lifts U by the hop");
            Assert.That(afterZ.U, Is.EqualTo(0.0).Within(1e-3), "homing Z keeps the hop, so G11 lowers U");
            Assert.That(afterU.U, Is.EqualTo(1.0).Within(1e-3), "homing U drops the hop, so G11 leaves U lifted");
        });
    }

    /// <summary>A homing macro moves without the workplace offset</summary>
    /// <remarks>
    /// RRF truth: DoHome runs the macro as SystemHelperMacroCode, which sets runningSystemMacro, and the move code
    /// (GCodes.cpp) does not apply workplace offsets to commands in system macros. Seen on the emulation bench: with
    /// "G10 L2 P1 X20" and G54, G28 X running "G92 X0" and "G1 X10" leaves X's machinePosition 10
    /// </remarks>
    [Test]
    public async Task AHomingMacroIgnoresTheWorkplaceOffset()
    {
        await using Bench bench = await StartAsync(true, sd => sd.WriteSys("homex.g", "G92 X0\nG1 X10 F6000\n"));
        await bench.Host.ExecuteCodeAsync("G10 L2 P1 X20");
        await bench.Host.ExecuteCodeAsync("G54");

        await bench.Host.ExecuteCodeAsync("G28 X");
        await bench.Host.ExecuteCodeAsync("M400");

        Assert.That(await bench.Host.ReadModelAsync(model => model.Move.Axes[0].MachinePosition!.Value), Is.EqualTo(10.0).Within(1e-3));
    }

    /// <summary>A macro a homing macro calls also moves without the workplace offset, unlike the same macro called by M98</summary>
    /// <remarks>
    /// RRF truth: runningSystemMacro is inherited by nested macros (GCodeMachineState.cpp). Seen on the emulation bench:
    /// with "G10 L2 P1 Y20" and G54, G28 Y whose homey.g calls sub.g ("G92 Y0", "G1 Y10") leaves Y's machinePosition
    /// 10, and M98 P"sub.g" then leaves it 30
    /// </remarks>
    [Test]
    public async Task AMacroCalledByAHomingMacroIgnoresTheWorkplaceOffset()
    {
        await using Bench bench = await StartAsync(true, sd =>
        {
            sd.WriteSys("homey.g", "M98 P\"sub.g\"\n");
            sd.WriteSys("sub.g", "G92 Y0\nG1 Y10 F6000\n");
        });
        await bench.Host.ExecuteCodeAsync("G10 L2 P1 Y20");
        await bench.Host.ExecuteCodeAsync("G54");

        await bench.Host.ExecuteCodeAsync("G28 Y");
        await bench.Host.ExecuteCodeAsync("M400");
        double homing = await bench.Host.ReadModelAsync(model => model.Move.Axes[1].MachinePosition!.Value);
        await bench.Host.ExecuteCodeAsync("M98 P\"sub.g\"");
        await bench.Host.ExecuteCodeAsync("M400");
        double called = await bench.Host.ReadModelAsync(model => model.Move.Axes[1].MachinePosition!.Value);

        Assert.Multiple(() =>
        {
            Assert.That(homing, Is.EqualTo(10.0).Within(1e-3), "inside G28 the offset is not applied");
            Assert.That(called, Is.EqualTo(30.0).Within(1e-3), "called by M98 it is");
        });
    }

    /// <summary>A homing macro's extrusion is not scaled by M221</summary>
    /// <remarks>
    /// RRF truth: GCodes.cpp sets applyM220M221 only when not running a system macro. Seen on the emulation bench: with
    /// M83 and "M221 S50", G28 X running "G1 X10 E10" moves the extruder 10, and the same G1 outside it moves it 5
    /// </remarks>
    [Test]
    public async Task AHomingMacroIgnoresTheExtrusionFactor()
    {
        await using Bench bench = await Bench.With(Machines.Xyze, Machines.OneTool, "M83", Machines.Xyze.Homed)
                                             .WithSd(sd => sd.WriteSys("homex.g", "G92 X0\nG1 X10 E10 F6000\n"))
                                             .StartAsync();
        await bench.Host.ExecuteCodeAsync("M221 S50");

        float homing = (await bench.RunMoveAsync("G28 X")).Extrusion(Machines.EDriver);
        float outside = (await bench.RunMoveAsync("G1 X20 E10 F6000")).Extrusion(Machines.EDriver);

        Assert.Multiple(() =>
        {
            Assert.That(homing, Is.EqualTo(10.0f * Machines.EStepsPerMm).Within(1e-2f), "the homing macro extrudes all 10");
            Assert.That(outside, Is.EqualTo(5.0f * Machines.EStepsPerMm).Within(1e-2f), "outside it M221 halves the extrusion");
        });
    }

    /// <summary>A homing macro moves without the G68 coordinate rotation</summary>
    /// <remarks>
    /// RRF truth: GCodeBuffer::DoingCoordinateRotation is false while running a system macro. Seen on the emulation
    /// bench: after "G68 X0 Y0 R90", G28 X running "G92 X0 Y0" and "G1 X10" leaves X's machinePosition 10 and Y's 0
    /// </remarks>
    [Test]
    [Category("KnownGap")]
    public async Task AHomingMacroIgnoresCoordinateRotation()
    {
        await using Bench bench = await StartAsync(true, sd => sd.WriteSys("homex.g", "G92 X0 Y0\nG1 X10 F6000\n"));
        string rotate = await bench.Host.ExecuteCodeAsync("G68 X0 Y0 R90");

        string reply = await bench.Host.ExecuteCodeAsync("G28 X");
        await bench.Host.ExecuteCodeAsync("M400");
        (double x, double y) = await bench.Host.ReadModelAsync(model => (model.Move.Axes[0].MachinePosition!.Value, model.Move.Axes[1].MachinePosition!.Value));

        Assert.Multiple(() =>
        {
            Assert.That(rotate, Reply.IsEmpty, "G68 turns the rotation on");
            Assert.That(reply, Reply.IsEmpty);
            Assert.That(x, Is.EqualTo(10.0).Within(1e-3));
            Assert.That(y, Is.EqualTo(0.0).Within(1e-3));
        });
    }

    /// <summary>A homing macro's moves are not scaled by M220</summary>
    /// <remarks>
    /// RRF truth: GCodes.cpp sets applyM220M221 only when not running a system macro. Seen on the emulation bench: with
    /// "M220 S50", G28 X running "G1 X50 F600" took about 28 s and the same G1 outside it about 52 s
    /// </remarks>
    [Test]
    public async Task AHomingMacroIgnoresTheSpeedFactor()
    {
        await using Bench bench = await StartAsync(true, sd => sd.WriteSys("homex.g", "G92 X0\nG1 X50 F600\n"));
        await bench.Host.ExecuteCodeAsync("M220 S50");

        float homing = (await bench.RunMoveAsync("G28 X")).Max(move => MoveCapture.MmPerSecond(move.Header.TopSpeed));
        float outside = (await bench.RunMoveAsync("G1 X0 F600")).Max(move => MoveCapture.MmPerSecond(move.Header.TopSpeed));

        Assert.Multiple(() =>
        {
            Assert.That(homing, Is.EqualTo(10.0f).Within(1e-3f), "the homing macro moves at F600");
            Assert.That(outside, Is.EqualTo(5.0f).Within(1e-3f), "outside it M220 halves the speed");
        });
    }

    /// <summary>
    /// After a homing macro G28 waits for its moves to finish, before it runs the next macro and before it answers
    /// </summary>
    /// <remarks>
    /// RRF truth: the homing2 state (GCodes4.cpp) calls LockCurrentMovementSystemAndWaitForStandstill after each
    /// homing macro, before it checks what was homed and either runs the next macro or finishes
    /// </remarks>
    [Test]
    [Category("KnownGap")]
    public async Task G28WaitsForTheMacrosMovesToFinish()
    {
        using SteppedTimeline timeline = new();
        await using Bench bench = await Bench.With(Machines.Xyz, OrderGlobal, Machines.Xyz.Homed)
                                             .WithSd(sd =>
                                             {
                                                 sd.WriteSys("homex.g", "G92 X0\nG1 X50 F600\nset global.order = global.order ^ \"X\"\n");
                                                 sd.WriteSys("homey.g", Macro("Y", "G92 Y0"));
                                             })
                                             .SteppedBy(timeline).StartAsync();
        await timeline.WhileRunningAsync(() => bench.Host.ExecuteCodeAsync("G90"));

        Task<string> reply = bench.Host.ExecuteCodeAsync("G28 X Y");
        string xDone = await bench.Host.SettledValueAsync(model => model.Global["order"].ToString(), "X");
        await Task.Delay(StandstillWaits.Settle);
        string whileMoving = await bench.Host.ReadModelAsync(model => model.Global["order"].ToString());
        bool answeredWhileMoving = reply.IsCompleted;
        string answer = await timeline.WhileRunningAsync(() => reply);

        Assert.Multiple(async () =>
        {
            Assert.That(xDone, Is.EqualTo("X"), "homex.g ran to its end while its move was held");
            Assert.That(whileMoving, Is.EqualTo("X"), "homey.g waited for homex.g's move");
            Assert.That(answeredWhileMoving, Is.False, "G28 did not answer while the move was held");
            Assert.That(answer, Reply.IsEmpty);
            Assert.That(await OrderAsync(bench), Reply.IsSuccess("XY"));
            Assert.That(await bench.Host.ReadModelAsync(model => model.Move.Axes[0].MachinePosition!.Value), Is.EqualTo(50.0).Within(1e-3));
        });
    }

    /// <summary>A homeall.g that homes only some axes leaves the rest to their own macros, lowest first</summary>
    /// <remarks>
    /// RRF truth: homing2 (GCodes4.cpp) removes the axes the macro homed from toBeHomed and goes back to homing1, where
    /// the kinematics names homeall.g only while every axis is still to be homed. Seen on the emulation bench: a bare G28
    /// whose homeall.g homes only X runs homeall.g, homey.g, homez.g, and every axis ends homed
    /// </remarks>
    [Test]
    public async Task AHomeallThatHomesSomeAxesLeavesTheRestToTheirMacros()
    {
        await using Bench bench = await StartAsync(false, sd =>
        {
            sd.WriteSys("homeall.g", Macro("[all]", "G92 X0"));
            sd.WriteSys("homey.g", Macro("[y]", "G92 Y0"));
            sd.WriteSys("homez.g", Macro("[z]", "G92 Z0"));
        });

        string reply = await bench.Host.ExecuteCodeAsync("G28");

        Assert.Multiple(async () =>
        {
            Assert.That(reply, Reply.IsEmpty);
            Assert.That(await OrderAsync(bench), Reply.IsSuccess("[all][y][z]"));
            Assert.That(await HomedAsync(bench), Is.EqualTo(new[] { true, true, true }));
        });
    }

    /// <summary>A homing macro's moves still apply the current tool's offset</summary>
    /// <remarks>
    /// RRF truth: the move code (GCodes.cpp) drops only the workplace offset for a system macro; the tool offset goes
    /// with G53 alone. Seen on the emulation bench: with T0 offset by "G10 P0 X5", G28 Z running "G1 X10" leaves X's
    /// machinePosition 5 and userPosition 10
    /// </remarks>
    [Test]
    public async Task AHomingMacroAppliesTheToolOffset()
    {
        await using Bench bench = await Bench.With(Machines.Xyze, Machines.OneTool, "G10 P0 X5", Machines.Xyze.Homed)
                                             .WithSd(sd => sd.WriteSys("homez.g", "G92 Z0\nG1 X10 F6000\n"))
                                             .StartAsync();

        await bench.Host.ExecuteCodeAsync("G28 Z");
        await bench.Host.ExecuteCodeAsync("M400");

        Assert.That(await bench.Host.ReadModelAsync(model => model.Move.Axes[0].MachinePosition!.Value), Is.EqualTo(5.0).Within(1e-3));
    }

    /// <summary>A homing macro's arc moves without the workplace offset</summary>
    /// <remarks>
    /// RRF truth: DoArcMove (GCodes.cpp) adds the workplace offset to the end point only when not running a system macro.
    /// Seen on the emulation bench: with "G10 L2 P1 X20 Y20" and G54, G28 Y running "G92 Y0" and "G2 X0 Y10 I0 J5" leaves
    /// X's machinePosition 0 and Y's 10
    /// </remarks>
    [Test]
    [Category("KnownGap")]
    public async Task AHomingMacrosArcIgnoresTheWorkplaceOffset()
    {
        await using Bench bench = await StartAsync(true, sd => sd.WriteSys("homey.g", "G92 Y0\nG2 X0 Y10 I0 J5 F6000\n"));
        await bench.Host.ExecuteCodeAsync("G10 L2 P1 X20 Y20");
        await bench.Host.ExecuteCodeAsync("G54");

        string reply = await bench.Host.ExecuteCodeAsync("G28 Y");
        await bench.Host.ExecuteCodeAsync("M400");
        (double x, double y) = await bench.Host.ReadModelAsync(model => (model.Move.Axes[0].MachinePosition!.Value, model.Move.Axes[1].MachinePosition!.Value));

        Assert.Multiple(() =>
        {
            Assert.That(reply, Reply.IsEmpty);
            Assert.That(x, Is.EqualTo(0.0).Within(1e-3));
            Assert.That(y, Is.EqualTo(10.0).Within(1e-3));
        });
    }

    /// <summary>A homing macro's straight probe moves without the workplace offset</summary>
    /// <remarks>
    /// RRF truth: StraightProbe (GCodes6.cpp) adds the workplace offset to the target only when not running a system
    /// macro. Seen on the emulation bench: with "G10 L2 P1 X20" and G54, G28 X running "G92 X0" and "G38.3 K0 X10",
    /// with the probe never triggering, leaves X's machinePosition 10; the same G38.3 outside it reaches 30
    /// </remarks>
    [Test]
    [Category("KnownGap")]
    public async Task AHomingMacrosStraightProbeIgnoresTheWorkplaceOffset()
    {
        await using Bench bench = await StartAsync(true, sd => sd.WriteSys("homex.g", "G92 X0\nG38.3 K0 X10\n"), ProbeLine);
        await bench.Host.ExecuteCodeAsync("G10 L2 P1 X20");
        await bench.Host.ExecuteCodeAsync("G54");

        string reply = await bench.Host.ExecuteCodeAsync("G28 X");
        await bench.Host.ExecuteCodeAsync("M400");

        Assert.Multiple(async () =>
        {
            Assert.That(reply, Reply.IsEmpty);
            Assert.That(await bench.Host.ReadModelAsync(model => model.Move.Axes[0].MachinePosition!.Value), Is.EqualTo(10.0).Within(1e-3));
        });
    }
}
