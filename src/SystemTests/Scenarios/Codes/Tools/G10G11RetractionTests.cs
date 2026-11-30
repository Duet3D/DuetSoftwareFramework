using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using DuetAPI;
using DuetAPI.ObjectModel;
using DuetControlServer.Link.Protocol.Shared;
using NUnit.Framework;
using static System.FormattableString;

namespace SystemTests.Scenarios.Codes.Tools;

/// <summary>G10 without L or P, and G11: firmware retraction of the current tool</summary>
/// <remarks>
/// GCodes2.cpp cases 10 and 11 call GCodes::RetractFilament (GCodes.cpp). The Z hop of a retraction and the
/// unretraction that follows an unhop are queued by the doingFirmwareRetraction and doingFirmwareUnRetraction
/// states (GCodes4.cpp), so each is a separate move after the first
/// </remarks>
[TestFixture]
[GCode("G10", "G11")]
public class G10G11RetractionTests : BenchFixture
{
    /// <summary>Retraction length, extra length on unretraction and Z hop of tool 0, mm</summary>
    private const float Length = 2.0f, Extra = 0.5f, Hop = 0.4f;

    /// <summary>Retraction and unretraction speeds of tool 0, mm/s</summary>
    private const float Speed = 10.0f, UnretractSpeed = 5.0f;

    /// <summary>Tool 0's retraction settings, which every scenario starts from</summary>
    private static readonly string Retraction = Invariant($"M207 P0 S{Length} R{Extra} F{Speed * 60} T{UnretractSpeed * 60} Z{Hop}");

    /// <summary>Index of the Z axis in move.axes for <see cref="Machines.Xyze"/></summary>
    private const int ZAxis = 2;

    /// <summary>Long enough for a code that is not waiting to have finished many times over</summary>
    private static readonly TimeSpan Settle = TimeSpan.FromMilliseconds(250);

    /// <summary>The extrusion, in microsteps, that a length of filament takes on <see cref="Machines.EDriver"/></summary>
    private static float EMicrosteps(float mm) => mm * Machines.EStepsPerMm;

    /// <summary>The steps a Z travel takes</summary>
    private static int ZSteps(float mm) => (int)MathF.Round(mm * Machines.ZStepsPerMm);

    /// <summary>X, Y, Z and E homed, tool 0 selected with <see cref="Retraction"/></summary>
    private static Task<Bench> StartHomedAsync(params ConfigPart[] extra)
        => Bench.StartAsync([Machines.Xyze, Machines.OneTool, Retraction, Machines.Xyze.Homed, .. extra]);

    /// <summary>Tool 0's retraction state</summary>
    private static Task<(bool Retracted, float ActualZHop)> ToolStateAsync(Bench bench)
        => bench.Host.ReadModelAsync(model => (model.Tools[0]!.IsRetracted, model.Tools[0]!.Retraction.ActualZHop));

    /// <summary>move.extruders[0].position once it reaches the given value, or its last reading</summary>
    private static Task<double> ExtruderPositionAsync(Bench bench, double expected)
        => bench.Host.SettledNumberAsync(model => model.Move.Extruders.Count > 0 ? model.Move.Extruders[0].Position : null, expected);

    /// <summary>The user position of Z, once it has settled</summary>
    private static Task<double> UserZAsync(Bench bench)
        => bench.Host.SettledNumberAsync(model => model.Move.Axes[ZAxis].UserPosition);

    /// <summary>Run job.gcode and wait until it has ended</summary>
    private static async Task RunJobAsync(Bench bench)
    {
        const string file = "0:/gcodes/job.gcode";
        await bench.Host.ExecuteCodeAsync($"M32 \"{file}\"");
        await bench.Host.WaitForModelAsync(model => model.Job.LastFileName, file, "the job to end");
        await bench.Host.WaitForStatusAsync(MachineStatus.Idle);
    }

    /// <summary>One move, for the reads MoveCapture makes of a list of them</summary>
    private static ScheduledMove[] One(ScheduledMove move) => [move];

    /// <summary>Assert that a move turns only the given driver of <see cref="Machines.DriverBoard"/></summary>
    private static void AssertOnly(ScheduledMove move, byte driver, string what)
        => Assert.That(One(move).DriversMoved(), Is.EqualTo(new[] { (Machines.DriverBoard, driver) }), what);

    #region G10

    /// <summary>
    /// G10 retracts the current tool's extruder by the retraction length at the retraction speed, then lifts Z by the
    /// hop in a move of its own. The hop is left out of the user position
    /// </summary>
    /// <remarks>
    /// RetractFilament sets the extruder to -length at retractSpeed times the drive count; doingFirmwareRetraction then
    /// adds the configured hop to the Z axes of the tool and records it as actualZHop. Regression: g10-firmware-retract
    /// </remarks>
    [Category("KnownGap")]
    [Test]
    public async Task G10RetractsAndThenHops()
    {
        await using Bench bench = await StartHomedAsync();

        IReadOnlyList<ScheduledMove> moves = await bench.RunMoveAsync("G10");
        (bool retracted, float actualZHop) = await ToolStateAsync(bench);
        double userZ = await UserZAsync(bench);
        Assert.That(moves, Has.Count.EqualTo(2), "a retraction, then a hop");
        Assert.Multiple(() =>
        {
            AssertOnly(moves[0], Machines.EDriver, "the retraction moves the extruder alone");
            Assert.That(One(moves[0]).Extrusion(Machines.EDriver), Is.EqualTo(-EMicrosteps(Length)).Within(1e-2f), "by the retraction length");
            Assert.That(MoveCapture.MmPerSecond(moves[0].Header.TopSpeed), Is.EqualTo(Speed).Within(1e-3f), "at the retraction speed");
            AssertOnly(moves[1], Machines.ZDriver, "the hop moves Z alone");
            Assert.That(One(moves[1]).Steps(Machines.ZDriver), Is.EqualTo(ZSteps(Hop)), "by the configured hop");
            Assert.That(retracted, Is.True, "tools[0].isRetracted");
            Assert.That(actualZHop, Is.EqualTo(Hop).Within(1e-4f), "tools[0].retraction.actualZHop is the hop made");
            Assert.That(userZ, Is.Zero.Within(1e-3), "the hop is not part of the user position");
        });
    }

    /// <summary>G10 replies nothing</summary>
    [Category("KnownGap")]
    [Test]
    public async Task G10RepliesNothing()
    {
        await using Bench bench = await StartHomedAsync();

        Assert.That(await bench.Host.ExecuteCodeAsync("G10"), Reply.IsEmpty);
    }

    /// <summary>With Z not homed, G10 retracts without hopping</summary>
    /// <remarks>RetractFilament hops only if every Z axis of the tool is homed</remarks>
    [Category("KnownGap")]
    [Test]
    public async Task G10DoesNotHopWhileZIsNotHomed()
    {
        await using Bench bench = await Bench.StartAsync(Machines.Xyze, Machines.OneTool, Retraction);

        IReadOnlyList<ScheduledMove> moves = await bench.RunMoveAsync("G10");
        (bool retracted, float actualZHop) = await ToolStateAsync(bench);
        Assert.Multiple(() =>
        {
            Assert.That(moves, Has.Count.EqualTo(1), "the retraction only");
            Assert.That(moves.Extrusion(Machines.EDriver), Is.EqualTo(-EMicrosteps(Length)).Within(1e-2f), "the extruder retracts");
            Assert.That(moves.Steps(Machines.ZDriver), Is.Zero, "Z does not move");
            Assert.That(retracted, Is.True, "tools[0].isRetracted");
            Assert.That(actualZHop, Is.Zero, "tools[0].retraction.actualZHop");
        });
    }

    /// <summary>The hop is cut short at the Z axis limit, and the shorter hop is the one recorded</summary>
    /// <remarks>doingFirmwareRetraction limits the hop with Kinematics::LimitPosition and keeps what fits</remarks>
    [Category("KnownGap")]
    [Test]
    public async Task G10CapsTheHopAtTheAxisLimit()
    {
        const float headroom = 0.25f;
        await using Bench bench = await StartHomedAsync();
        await bench.Host.ExecuteCodeAsync(Invariant($"G92 Z{Machines.ZMax - headroom}"));

        IReadOnlyList<ScheduledMove> moves = await bench.RunMoveAsync("G10");
        (_, float actualZHop) = await ToolStateAsync(bench);
        Assert.Multiple(() =>
        {
            Assert.That(moves.Steps(Machines.ZDriver), Is.EqualTo(ZSteps(headroom)), "Z rises only to the limit");
            Assert.That(actualZHop, Is.EqualTo(headroom).Within(1e-4f), "tools[0].retraction.actualZHop is the hop that fitted");
        });
    }

    /// <summary>A second G10 does nothing while the tool is retracted</summary>
    /// <remarks>RetractFilament acts only when the requested state differs from Tool::IsRetracted</remarks>
    [Category("KnownGap")]
    [Test]
    public async Task G10WhileRetractedDoesNothing()
    {
        await using Bench bench = await StartHomedAsync();
        await bench.RunMoveAsync("G10");

        IReadOnlyList<ScheduledMove> moves = await bench.RunMoveAsync("G10");
        Assert.Multiple(async () =>
        {
            Assert.That(moves, Is.Empty, "nothing moves");
            Assert.That(await ToolStateAsync(bench), Is.EqualTo((true, Hop)), "the tool stays retracted with the first hop");
        });
    }

    /// <summary>With no tool selected, G10 and G11 do nothing</summary>
    [Category("KnownGap")]
    [Test]
    public async Task G10AndG11WithNoToolDoNothing()
    {
        await using Bench bench = await StartHomedAsync("T-1");

        string retract = await bench.Host.ExecuteCodeAsync("G10");
        string unretract = await bench.Host.ExecuteCodeAsync("G11");
        await bench.Host.ExecuteCodeAsync("M400");
        Assert.Multiple(async () =>
        {
            Assert.That(retract, Reply.IsEmpty, "G10 succeeds");
            Assert.That(unretract, Reply.IsEmpty, "G11 succeeds");
            Assert.That(bench.CanMaster.ScheduledMoves(), Is.Empty, "nothing moves");
            Assert.That(await ToolStateAsync(bench), Is.EqualTo((false, 0.0f)), "tool 0 is untouched");
        });
    }

    /// <summary>
    /// With a zero length and no hop, G10 does nothing and the tool does not become retracted, so a G11 after it does
    /// not extrude the extra length either
    /// </summary>
    /// <remarks>
    /// RetractFilament calls SetRetracted only when there is a retraction or a hop to make, and G11 acts only on a
    /// retracted tool, so the extra length set with M207 R is never extruded. This may be an RRF bug; whether DSF keeps
    /// it needs a decision. Until then it is pinned as RRF behaves
    /// </remarks>
    [Test]
    public async Task G10WithNothingToDoLeavesTheToolUnretracted()
    {
        await using Bench bench = await StartHomedAsync("M207 P0 S0 R1 Z0");

        IReadOnlyList<ScheduledMove> retract = await bench.RunMoveAsync("G10");
        (bool retracted, _) = await ToolStateAsync(bench);
        IReadOnlyList<ScheduledMove> unretract = await bench.RunMoveAsync("G11");
        Assert.Multiple(() =>
        {
            Assert.That(retract, Is.Empty, "G10 moves nothing");
            Assert.That(retracted, Is.False, "tools[0].isRetracted stays false");
            Assert.That(unretract, Is.Empty, "G11 does not extrude the extra length");
        });
    }

    /// <summary>With a zero length and a hop, G10 only hops, and the tool becomes retracted</summary>
    [Category("KnownGap")]
    [Test]
    public async Task G10WithZeroLengthOnlyHops()
    {
        await using Bench bench = await StartHomedAsync("M207 P0 S0 R0");

        IReadOnlyList<ScheduledMove> moves = await bench.RunMoveAsync("G10");
        Assert.That(moves, Has.Count.EqualTo(1), "one move");
        Assert.Multiple(async () =>
        {
            AssertOnly(moves[0], Machines.ZDriver, "the hop");
            Assert.That(moves.Steps(Machines.ZDriver), Is.EqualTo(ZSteps(Hop)), "by the configured hop");
            Assert.That(await ToolStateAsync(bench), Is.EqualTo((true, Hop)), "the tool is retracted");
        });
    }

    /// <summary>
    /// A tool with two drives retracts each of them by the full length, at the retraction speed times the number of
    /// drives
    /// </summary>
    /// <remarks>
    /// RetractFilament sets every drive of the tool to -length, not a share of it by the mix, and the feed rate to
    /// retractSpeed times Tool::DriveCount
    /// </remarks>
    [Category("KnownGap")]
    [Test]
    public async Task G10RetractsEveryDriveOfTheTool()
    {
        const byte secondDriver = Machines.EDriver + 1;
        string twoDrives = Invariant($"""
            M569 P{Expansion.Driver(Machines.DriverBoard, secondDriver)} S1
            M584 E{Expansion.Driver(Machines.DriverBoard, Machines.EDriver)}:{Expansion.Driver(Machines.DriverBoard, secondDriver)}
            M92 E{Machines.EStepsPerMm}:{Machines.EStepsPerMm}
            M563 P0 D0:1
            T0
            """);
        await using Bench bench = await Bench.StartAsync(Machines.Xyze, twoDrives, Retraction, Machines.Xyze.Homed);

        IReadOnlyList<ScheduledMove> moves = await bench.RunMoveAsync("G10");
        Assert.Multiple(() =>
        {
            Assert.That(moves.Extrusion(Machines.EDriver), Is.EqualTo(-EMicrosteps(Length)).Within(1e-2f), "the first drive");
            Assert.That(moves.Extrusion(secondDriver), Is.EqualTo(-EMicrosteps(Length)).Within(1e-2f), "the second drive");
            Assert.That(MoveCapture.MmPerSecond(moves[0].Header.TopSpeed), Is.EqualTo(Speed * 2).Within(1e-3f), "at the retraction speed times two");
        });
    }

    /// <summary>The extrusion factor does not scale a retraction</summary>
    /// <remarks>The retraction is a special move, made without applying M221</remarks>
    [Category("KnownGap")]
    [Test]
    public async Task G10IgnoresTheExtrusionFactor()
    {
        await using Bench bench = await StartHomedAsync("M221 S50");

        IReadOnlyList<ScheduledMove> moves = await bench.RunMoveAsync("G10");
        Assert.That(moves.Extrusion(Machines.EDriver), Is.EqualTo(-EMicrosteps(Length)).Within(1e-2f));
    }

    /// <summary>
    /// The retraction and the unretraction are planned with the extruder's acceleration for both ramps, and without
    /// pressure advance
    /// </summary>
    /// <remarks>
    /// Regression: g10-firmware-retract and g11-unretract, whose moves carry the M201 E acceleration as acceleration and
    /// deceleration, and usePressureAdvance clear
    /// </remarks>
    [Category("KnownGap")]
    [TestCase("G10", TestName = "G10 is planned with the extruder acceleration and no pressure advance")]
    [TestCase("G11", TestName = "G11 is planned with the extruder acceleration and no pressure advance")]
    public async Task RetractionMovesUseTheExtruderAcceleration(string code)
    {
        await using Bench bench = await StartHomedAsync("M207 P0 Z0");
        if (code == "G11")
        {
            await bench.RunMoveAsync("G10");
        }

        IReadOnlyList<ScheduledMove> moves = await bench.RunMoveAsync(code);
        Assert.That(moves, Has.Count.EqualTo(1), "one extruder move");
        Assert.Multiple(() =>
        {
            Assert.That(MoveCapture.MmPerSecondSquared(moves[0].Header.Acceleration), Is.EqualTo(Machines.EAcceleration).Within(1e-2f), "acceleration");
            Assert.That(MoveCapture.MmPerSecondSquared(moves[0].Header.Deceleration), Is.EqualTo(Machines.EAcceleration).Within(1e-2f), "deceleration");
            Assert.That(moves[0].Has(ScheduleMoveFlags.UsePressureAdvance), Is.False, "no pressure advance");
        });
    }

    /// <summary>
    /// move.extruders[0].position follows the retraction and the unretraction: down by the length, then up by the length
    /// and the extra length
    /// </summary>
    /// <remarks>Regression: g10-firmware-retract and g11-unretract, which report it going from 0 to -2 and back</remarks>
    [Category("KnownGap")]
    [Test]
    public async Task G10AndG11MoveTheExtruderPosition()
    {
        await using Bench bench = await StartHomedAsync();

        await bench.RunMoveAsync("G10");
        double retracted = await ExtruderPositionAsync(bench, -Length);
        await bench.RunMoveAsync("G11");
        double unretracted = await ExtruderPositionAsync(bench, Extra);
        Assert.Multiple(() =>
        {
            Assert.That(retracted, Is.EqualTo(-Length).Within(1e-3), "after G10");
            Assert.That(unretracted, Is.EqualTo(Extra).Within(1e-3), "after G11");
        });
    }

    /// <summary>
    /// With absolute extrusion, a retraction and unretraction leave the E coordinate alone, so the next absolute move
    /// extrudes from where the last one stopped
    /// </summary>
    /// <remarks>Special moves bypass the user position; M114 reports E unchanged after G10 and G11</remarks>
    [Test]
    public async Task G10AndG11LeaveTheAbsoluteECoordinateAlone()
    {
        await using Bench bench = await StartHomedAsync("M82", "G92 E10");
        await bench.RunMoveAsync("G10");
        await bench.RunMoveAsync("G11");

        IReadOnlyList<ScheduledMove> moves = await bench.RunMoveAsync("G1 E11 F600");
        Assert.That(moves.Extrusion(Machines.EDriver), Is.EqualTo(EMicrosteps(1.0f)).Within(1e-2f), "G1 E11 after E10 extrudes 1 mm");
    }

    /// <summary>
    /// A cold tool with cold extrusion forbidden is retracted and unretracted without its extruder moving, and without
    /// a warning
    /// </summary>
    /// <remarks>
    /// DDA::Prepare leaves out a drive Tool::ExtruderMovementAllowed refuses, which leaves the retraction with nothing to
    /// move; RetractFilament still sets the retracted state
    /// </remarks>
    [Category("KnownGap")]
    [Test]
    public async Task AColdToolIsRetractedWithoutMoving()
    {
        const int heater = 1;
        string hotEnd = $"""
            M308 S{heater} P"{Expansion.Temp(Machines.DriverBoard, heater)}" Y"thermistor"
            M950 H{heater} C"{Expansion.Out(Machines.DriverBoard, heater)}" T{heater}
            M563 P0 D0 H{heater}
            T0
            M302 P0
            """;
        await using Bench bench = await Bench.StartAsync(Machines.Xyze, hotEnd, Retraction);
        await bench.ReportHeaterAsync(heater, HeaterMode.Off, 25.0f);

        IReadOnlyList<ScheduledMove> retract = await bench.RunMoveAsync("G10");
        (bool retracted, _) = await ToolStateAsync(bench);
        IReadOnlyList<ScheduledMove> unretract = await bench.RunMoveAsync("G11");
        Assert.Multiple(async () =>
        {
            Assert.That(retract.Extrusion(Machines.EDriver), Is.Zero.Within(1e-2f), "G10 leaves the extruder still");
            Assert.That(retracted, Is.True, "tools[0].isRetracted is set all the same");
            Assert.That(unretract.Extrusion(Machines.EDriver), Is.Zero.Within(1e-2f), "G11 leaves the extruder still");
            Assert.That(await ToolStateAsync(bench), Is.EqualTo((false, 0.0f)), "and the tool is no longer retracted");
        });
    }

    /// <summary>G10 with an axis letter, S or R, and no P, is not a retraction</summary>
    /// <remarks>
    /// GCodes2.cpp case 10: any of P, R, S or a visible axis letter makes it SetOrReportOffsets on the current tool
    /// </remarks>
    [TestCase("G10 X1", TestName = "G10 with an axis letter is not a retraction")]
    [TestCase("G10 S0", TestName = "G10 with S is not a retraction")]
    [TestCase("G10 R0", TestName = "G10 with R is not a retraction")]
    public async Task G10WithToolParametersIsNotARetraction(string code)
    {
        await using Bench bench = await StartHomedAsync();

        IReadOnlyList<ScheduledMove> moves = await bench.RunMoveAsync(code);
        Assert.Multiple(async () =>
        {
            Assert.That(moves, Is.Empty, "nothing moves");
            Assert.That(await ToolStateAsync(bench), Is.EqualTo((false, 0.0f)), "the tool is not retracted");
        });
    }

    #endregion

    #region G11

    /// <summary>
    /// G11 lowers Z by the hop first, then extrudes the retraction length and the extra length at the unretraction
    /// speed, in a move of its own
    /// </summary>
    /// <remarks>
    /// RetractFilament queues the unhop and clears actualZHop; doingFirmwareUnRetraction then extrudes length + extra
    /// at unRetractSpeed times the drive count. Regression: g11-unretract
    /// </remarks>
    [Category("KnownGap")]
    [Test]
    public async Task G11UnhopsAndThenUnretracts()
    {
        await using Bench bench = await StartHomedAsync();
        await bench.RunMoveAsync("G10");

        IReadOnlyList<ScheduledMove> moves = await bench.RunMoveAsync("G11");
        Assert.That(moves, Has.Count.EqualTo(2), "an unhop, then an unretraction");
        Assert.Multiple(async () =>
        {
            AssertOnly(moves[0], Machines.ZDriver, "the unhop moves Z alone");
            Assert.That(One(moves[0]).Steps(Machines.ZDriver), Is.EqualTo(-ZSteps(Hop)), "down by the hop");
            AssertOnly(moves[1], Machines.EDriver, "the unretraction moves the extruder alone");
            Assert.That(One(moves[1]).Extrusion(Machines.EDriver), Is.EqualTo(EMicrosteps(Length + Extra)).Within(1e-2f), "by length + extra");
            Assert.That(MoveCapture.MmPerSecond(moves[1].Header.TopSpeed), Is.EqualTo(UnretractSpeed).Within(1e-3f), "at the unretraction speed");
            Assert.That(await ToolStateAsync(bench), Is.EqualTo((false, 0.0f)), "the tool is no longer retracted and has no hop");
            Assert.That(await UserZAsync(bench), Is.Zero.Within(1e-3), "the user position is unchanged");
        });
    }

    /// <summary>G11 replies nothing</summary>
    [Category("KnownGap")]
    [Test]
    public async Task G11RepliesNothing()
    {
        await using Bench bench = await StartHomedAsync();
        await bench.RunMoveAsync("G10");

        Assert.That(await bench.Host.ExecuteCodeAsync("G11"), Reply.IsEmpty);
    }

    /// <summary>G11 undoes the hop that was capped at the axis limit, not the configured one</summary>
    [Category("KnownGap")]
    [Test]
    public async Task G11UndoesTheCappedHop()
    {
        const float headroom = 0.25f;
        await using Bench bench = await StartHomedAsync();
        await bench.Host.ExecuteCodeAsync(Invariant($"G92 Z{Machines.ZMax - headroom}"));
        await bench.RunMoveAsync("G10");

        IReadOnlyList<ScheduledMove> moves = await bench.RunMoveAsync("G11");
        Assert.That(moves.Steps(Machines.ZDriver), Is.EqualTo(-ZSteps(headroom)));
    }

    /// <summary>G11 does nothing when the tool is not retracted</summary>
    [Category("KnownGap")]
    [Test]
    public async Task G11WhenNotRetractedDoesNothing()
    {
        await using Bench bench = await StartHomedAsync();

        string reply = await bench.Host.ExecuteCodeAsync("G11");
        await bench.Host.ExecuteCodeAsync("M400");
        Assert.Multiple(() =>
        {
            Assert.That(reply, Reply.IsEmpty, "G11 succeeds");
            Assert.That(bench.CanMaster.ScheduledMoves(), Is.Empty, "nothing moves");
        });
    }

    /// <summary>
    /// M207 between G10 and G11: G11 undoes the hop G10 made, but extrudes the length and extra length set since
    /// </summary>
    /// <remarks>The unhop uses actualZHop; doingFirmwareUnRetraction reads the tool's settings when it runs</remarks>
    [Category("KnownGap")]
    [Test]
    public async Task G11UsesTheHopMadeAndTheCurrentLengths()
    {
        const float newLength = 3.0f, newExtra = 0.0f, newHop = 1.0f;
        await using Bench bench = await StartHomedAsync();
        await bench.RunMoveAsync("G10");
        await bench.Host.ExecuteCodeAsync(Invariant($"M207 P0 S{newLength} R{newExtra} Z{newHop}"));

        IReadOnlyList<ScheduledMove> moves = await bench.RunMoveAsync("G11");
        Assert.Multiple(() =>
        {
            Assert.That(moves.Steps(Machines.ZDriver), Is.EqualTo(-ZSteps(Hop)), "Z comes down by the hop G10 made");
            Assert.That(moves.Extrusion(Machines.EDriver), Is.EqualTo(EMicrosteps(newLength + newExtra)).Within(1e-2f), "the new length + extra is extruded");
        });
    }

    /// <summary>
    /// When Z loses its homing between G10 and G11, the hop is dropped: G11 only unretracts and Z stays raised
    /// </summary>
    /// <remarks>
    /// GCodes::SetAxisNotHomed calls Tool::CheckZHopsValid, which zeroes actualZHop for a tool whose Z axis is no longer
    /// homed. This is intended: moving Z to undo a hop on an axis whose position is no longer known could crash it
    /// </remarks>
    [Category("KnownGap")]
    [Test]
    public async Task G11DropsTheHopWhenZLostItsHoming()
    {
        await using Bench bench = await StartHomedAsync();
        await bench.RunMoveAsync("G10");
        await bench.Host.ExecuteCodeAsync("M18 Z");
        (_, float hopAfterUnhoming) = await ToolStateAsync(bench);

        IReadOnlyList<ScheduledMove> moves = await bench.RunMoveAsync("G11");
        Assert.Multiple(() =>
        {
            Assert.That(hopAfterUnhoming, Is.Zero, "tools[0].retraction.actualZHop is cleared when Z is no longer homed");
            Assert.That(moves.Steps(Machines.ZDriver), Is.Zero, "G11 does not move Z");
            Assert.That(moves.Extrusion(Machines.EDriver), Is.EqualTo(EMicrosteps(Length + Extra)).Within(1e-2f), "but still unretracts");
        });
    }

    #endregion

    #region State and ordering

    /// <summary>
    /// Changing tool while retracted moves the hop into the user position and clears it, and leaves the tool
    /// retracted, so G11 afterwards does not unhop
    /// </summary>
    /// <remarks>GCodes4.cpp tool change: currentUserPosition[Z] += GetActualZHop(), then SetActualZHop(0)</remarks>
    [Category("KnownGap")]
    [Test]
    public async Task AToolChangeKeepsTheHopInTheUserPosition()
    {
        await using Bench bench = await StartHomedAsync();
        await bench.RunMoveAsync("G10");

        await bench.Host.ExecuteCodeAsync("T-1");
        double userZ = await UserZAsync(bench);
        (bool retracted, float actualZHop) = await ToolStateAsync(bench);
        await bench.Host.ExecuteCodeAsync("T0");
        IReadOnlyList<ScheduledMove> moves = await bench.RunMoveAsync("G11");
        Assert.Multiple(() =>
        {
            Assert.That(userZ, Is.EqualTo(Hop).Within(1e-3), "the user position gains the hop");
            Assert.That(actualZHop, Is.Zero, "tools[0].retraction.actualZHop is cleared");
            Assert.That(retracted, Is.True, "tools[0].isRetracted stays set");
            Assert.That(moves.Steps(Machines.ZDriver), Is.Zero, "G11 does not unhop");
            Assert.That(moves.Extrusion(Machines.EDriver), Is.EqualTo(EMicrosteps(Length + Extra)).Within(1e-2f), "but unretracts");
        });
    }

    /// <summary>A job that ends with the tool retracted moves the hop into the user position and clears the retraction</summary>
    /// <remarks>GCodes::StopPrint, for every motion system's current tool</remarks>
    [Category("KnownGap")]
    [Test]
    public async Task TheEndOfAJobClearsTheRetraction()
    {
        await using Bench bench = await Bench.With(Machines.Xyze, Machines.OneTool, Retraction, Machines.Xyze.Homed)
                                             .WithSd(sd => sd.WriteGCode("job.gcode", "G10\n"))
                                             .StartAsync();

        await RunJobAsync(bench);
        Assert.Multiple(async () =>
        {
            Assert.That(bench.CanMaster.ScheduledSteps(Machines.ZDriver), Is.EqualTo(ZSteps(Hop)), "the job hopped");
            Assert.That(await ToolStateAsync(bench), Is.EqualTo((false, 0.0f)), "the tool is no longer retracted and has no hop");
            Assert.That(await UserZAsync(bench), Is.EqualTo(Hop).Within(1e-3), "the user position gains the hop");
        });
    }

    /// <summary>G10 and G11 do nothing for an object that has been cancelled</summary>
    /// <remarks>RetractFilament returns at once when MovementState::IsCurrentObjectCancelled</remarks>
    [Category("KnownGap")]
    [Test]
    public async Task G10ForACancelledObjectDoesNothing()
    {
        await using Bench bench = await StartHomedAsync();
        await bench.Host.ExecuteCodeAsync("M486 S0");
        await bench.Host.ExecuteCodeAsync("M486 C");

        IReadOnlyList<ScheduledMove> cancelled = await bench.RunMoveAsync("G10");
        (bool retracted, _) = await ToolStateAsync(bench);
        await bench.Host.ExecuteCodeAsync("M486 S1");
        IReadOnlyList<ScheduledMove> next = await bench.RunMoveAsync("G10");
        Assert.Multiple(() =>
        {
            Assert.That(cancelled, Is.Empty, "nothing moves for the cancelled object");
            Assert.That(retracted, Is.False, "and the tool is not retracted");
            Assert.That(next.Extrusion(Machines.EDriver), Is.EqualTo(-EMicrosteps(Length)).Within(1e-2f), "the next object retracts");
        });
    }

    /// <summary>G10 waits for the movement lock another channel holds</summary>
    /// <remarks>RetractFilament takes LockMovement before queuing its moves, and returns notFinished until it has it</remarks>
    [Category("KnownGap")]
    [Test]
    public async Task G10WaitsForTheMovementLock()
    {
        using SteppedTimeline timeline = new();
        await using Bench bench = await Bench.With(Machines.Xyze, Machines.OneTool, Retraction, Machines.Xyze.Homed)
                                             .SteppedBy(timeline)
                                             .StartAsync();

        await timeline.WhileRunningAsync(() => bench.Host.ExecuteCodeAsync("G90"));
        await bench.Host.ExecuteCodeAsync("G1 X20 F600", CodeChannel.Daemon);
        Task<string> standstill = bench.Host.ExecuteCodeAsync("M400", CodeChannel.Daemon);
        await Task.Delay(Settle);
        Task<string> retract = bench.Host.ExecuteCodeAsync("G10");
        await Task.Delay(Settle);
        bool retractedEarly = retract.IsCompleted;
        float extrusionEarly = bench.CanMaster.ScheduledExtrusion(Machines.EDriver);

        await timeline.WhileRunningAsync(() => standstill);
        await timeline.WhileRunningAsync(() => retract);
        Assert.Multiple(() =>
        {
            Assert.That(retractedEarly, Is.False, "G10 waits while the daemon's M400 holds the movement lock");
            Assert.That(extrusionEarly, Is.Zero.Within(1e-2f), "and queues nothing meanwhile");
        });
    }

    /// <summary>In a file, M207 between G10 and G11 changes the unretraction but not the retraction before it</summary>
    [Category("KnownGap")]
    [Test]
    public async Task M207InAFileTakesEffectInOrder()
    {
        const float newLength = 5.0f;
        await using Bench bench = await Bench.With(Machines.Xyze, Machines.OneTool, Retraction, Machines.Xyze.Homed)
                                             .WithSd(sd => sd.WriteGCode("job.gcode", Invariant($"G10\nM207 P0 S{newLength} R0\nG11\n")))
                                             .StartAsync();

        await RunJobAsync(bench);
        float[] extrusions = bench.CanMaster.ScheduledMoves()
                                  .Select(move => move.DriverFor(Machines.DriverBoard, Machines.EDriver)?.Extrusion ?? 0.0f)
                                  .Where(extrusion => extrusion != 0.0f)
                                  .ToArray();
        Assert.That(extrusions, Is.EqualTo(new[] { -EMicrosteps(Length), EMicrosteps(newLength) }).Within(1e-2f),
                    "G10 retracts the old length and G11 unretracts the new one");
    }

    #endregion
}
