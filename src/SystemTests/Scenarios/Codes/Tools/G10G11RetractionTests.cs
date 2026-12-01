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

/// <summary>
/// G10 without L or P, and G11: firmware retraction of the current tool. M103 and M101, Simplify3D's spellings of them,
/// drive every scenario too
/// </summary>
/// <remarks>
/// GCodes2.cpp cases 10 and 11, and M-code cases 103 and 101, call GCodes::RetractFilament (GCodes.cpp). The Z hop of a
/// retraction and the unretraction that follows an unhop are queued by the doingFirmwareRetraction and
/// doingFirmwareUnRetraction states (GCodes4.cpp), so each is a separate move after the first
/// </remarks>
[TestFixture]
[GCode("G10", "G11", "M101", "M103")]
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

    /// <summary>The codes that retract: bare G10, and M103</summary>
    private static readonly string[] RetractAliases = ["G10", "M103"];

    /// <summary>The codes that unretract: G11, and M101</summary>
    private static readonly string[] UnretractAliases = ["G11", "M101"];

    /// <summary>The retract and unretract code aliases</summary>
    private static readonly TestCaseData[] CodeAliases = [new("G10", "G11"), new("M103", "M101")];

    /// <summary>Every code of both spellings, with the code that retracts the tool first for those that unretract</summary>
    private static readonly TestCaseData[] EveryCode = [new("G10", null), new("M103", null), new("G11", "G10"), new("M101", "M103")];

    /// <summary>The retract and unretract code aliases with M18 Z, which un-homes Z alone, and M18, which un-homes every axis</summary>
    private static readonly TestCaseData[] CodeAliasesAndUnhoming =
        [new("G10", "G11", "M18 Z"), new("M103", "M101", "M18 Z"), new("G10", "G11", "M18"), new("M103", "M101", "M18")];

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

    /// <summary>The machine position of Z once it reaches the given value, or its last reading</summary>
    private static Task<double> MachineZAsync(Bench bench, double expected)
        => bench.Host.SettledNumberAsync(model => model.Move.Axes[ZAxis].MachinePosition, expected);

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

    #region Retraction

    /// <summary>
    /// A retraction retracts the current tool's extruder by the retraction length at the retraction speed, then lifts Z
    /// by the hop in a move of its own. The hop is left out of the user position
    /// </summary>
    /// <remarks>
    /// RetractFilament sets the extruder to -length at retractSpeed times the drive count; doingFirmwareRetraction then
    /// adds the configured hop to the Z axes of the tool and records it as actualZHop. Regression: g10-firmware-retract
    /// and m103-retract-legacy
    /// </remarks>
    [Category("KnownGap")]
    [TestCaseSource(nameof(RetractAliases))]
    public async Task RetractsAndThenHops(string retract)
    {
        await using Bench bench = await StartHomedAsync();

        IReadOnlyList<ScheduledMove> moves = await bench.RunMoveAsync(retract);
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

    /// <summary>With Z not homed, a retraction does not hop</summary>
    /// <remarks>RetractFilament hops only if every Z axis of the tool is homed</remarks>
    [Category("KnownGap")]
    [TestCaseSource(nameof(RetractAliases))]
    public async Task DoesNotHopWhileZIsNotHomed(string retract)
    {
        await using Bench bench = await Bench.StartAsync(Machines.Xyze, Machines.OneTool, Retraction);

        IReadOnlyList<ScheduledMove> moves = await bench.RunMoveAsync(retract);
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
    [TestCaseSource(nameof(RetractAliases))]
    public async Task CapsTheHopAtTheAxisLimit(string retract)
    {
        const float headroom = 0.25f;
        await using Bench bench = await StartHomedAsync();
        await bench.Host.ExecuteCodeAsync(Invariant($"G92 Z{Machines.ZMax - headroom}"));

        IReadOnlyList<ScheduledMove> moves = await bench.RunMoveAsync(retract);
        (_, float actualZHop) = await ToolStateAsync(bench);
        Assert.Multiple(() =>
        {
            Assert.That(moves.Steps(Machines.ZDriver), Is.EqualTo(ZSteps(headroom)), "Z rises only to the limit");
            Assert.That(actualZHop, Is.EqualTo(headroom).Within(1e-4f), "tools[0].retraction.actualZHop is the hop that fitted");
        });
    }

    /// <summary>
    /// With Z already at its limit there is no room to hop: the retraction is made alone, no hop is recorded, and the
    /// unretraction then leaves Z where it is
    /// </summary>
    /// <remarks>
    /// doingFirmwareRetraction returns to the normal state without a move when the hop that fits is not positive; the
    /// tool is still retracted, and with actualZHop zero RetractFilament queues no unhop
    /// </remarks>
    [Category("KnownGap")]
    [TestCaseSource(nameof(CodeAliases))]
    public async Task NoHopIsMadeWithZAtItsLimit(string retract, string unretract)
    {
        await using Bench bench = await StartHomedAsync();
        await bench.Host.ExecuteCodeAsync(Invariant($"G92 Z{Machines.ZMax}"));

        IReadOnlyList<ScheduledMove> retraction = await bench.RunMoveAsync(retract);
        (bool retracted, float actualZHop) = await ToolStateAsync(bench);
        IReadOnlyList<ScheduledMove> unretraction = await bench.RunMoveAsync(unretract);
        Assert.Multiple(() =>
        {
            Assert.That(retraction, Has.Count.EqualTo(1), $"{retract} makes the retraction alone");
            Assert.That(retraction.Extrusion(Machines.EDriver), Is.EqualTo(-EMicrosteps(Length)).Within(1e-2f), "by the retraction length");
            Assert.That(retracted, Is.True, "tools[0].isRetracted");
            Assert.That(actualZHop, Is.Zero, "tools[0].retraction.actualZHop records no hop");
            Assert.That(unretraction, Has.Count.EqualTo(1), $"{unretract} makes the unretraction alone");
            Assert.That(unretraction.Steps(Machines.ZDriver), Is.Zero, "Z does not move");
            Assert.That(unretraction.Extrusion(Machines.EDriver), Is.EqualTo(EMicrosteps(Length + Extra)).Within(1e-2f), "by length + extra");
        });
    }

    /// <summary>A second retraction does nothing while the tool is retracted, whichever spelling made either</summary>
    /// <remarks>RetractFilament acts only when the requested state differs from Tool::IsRetracted</remarks>
    [Category("KnownGap")]
    [Test]
    public async Task RetractingWhileRetractedDoesNothing([ValueSource(nameof(RetractAliases))] string first, [ValueSource(nameof(RetractAliases))] string second)
    {
        await using Bench bench = await StartHomedAsync();
        await bench.RunMoveAsync(first);

        IReadOnlyList<ScheduledMove> moves = await bench.RunMoveAsync(second);
        Assert.Multiple(async () =>
        {
            Assert.That(moves, Is.Empty, "nothing moves");
            Assert.That(await ToolStateAsync(bench), Is.EqualTo((true, Hop)), "the tool stays retracted with the first hop");
        });
    }

    /// <summary>With no tool selected, retracting and unretracting do nothing</summary>
    [Category("KnownGap")]
    [TestCaseSource(nameof(CodeAliases))]
    public async Task WithNoToolNothingHappens(string retract, string unretract)
    {
        await using Bench bench = await StartHomedAsync("T-1");

        string retractReply = await bench.Host.ExecuteCodeAsync(retract);
        string unretractReply = await bench.Host.ExecuteCodeAsync(unretract);
        await bench.Host.ExecuteCodeAsync("M400");
        Assert.Multiple(async () =>
        {
            Assert.That(retractReply, Reply.IsEmpty, $"{retract} succeeds");
            Assert.That(unretractReply, Reply.IsEmpty, $"{unretract} succeeds");
            Assert.That(bench.CanMaster.ScheduledMoves(), Is.Empty, "nothing moves");
            Assert.That(await ToolStateAsync(bench), Is.EqualTo((false, 0.0f)), "tool 0 is untouched");
        });
    }

    /// <summary>
    /// With a zero length and no hop, a retraction does nothing and the tool does not become retracted, so an
    /// unretraction after it does not extrude the extra length either
    /// </summary>
    /// <remarks>
    /// RetractFilament calls SetRetracted only when there is a retraction or a hop to make, and an unretraction acts only
    /// on a retracted tool, so the extra length set with M207 R is never extruded. This may be an RRF bug; whether DSF
    /// keeps it needs a decision. Until then it is pinned as RRF behaves
    /// </remarks>
    [TestCaseSource(nameof(CodeAliases))]
    public async Task NothingToRetractLeavesTheToolUnretracted(string retract, string unretract)
    {
        await using Bench bench = await StartHomedAsync("M207 P0 S0 R1 Z0");

        IReadOnlyList<ScheduledMove> retraction = await bench.RunMoveAsync(retract);
        (bool retracted, _) = await ToolStateAsync(bench);
        IReadOnlyList<ScheduledMove> unretraction = await bench.RunMoveAsync(unretract);
        Assert.Multiple(() =>
        {
            Assert.That(retraction, Is.Empty, $"{retract} moves nothing");
            Assert.That(retracted, Is.False, "tools[0].isRetracted stays false");
            Assert.That(unretraction, Is.Empty, $"{unretract} does not extrude the extra length");
        });
    }

    /// <summary>With a zero length and a hop, a retraction only hops, and the tool becomes retracted</summary>
    [Category("KnownGap")]
    [TestCaseSource(nameof(RetractAliases))]
    public async Task ZeroLengthOnlyHops(string retract)
    {
        await using Bench bench = await StartHomedAsync("M207 P0 S0 R0");

        IReadOnlyList<ScheduledMove> moves = await bench.RunMoveAsync(retract);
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
    [TestCaseSource(nameof(RetractAliases))]
    public async Task RetractsEveryDriveOfTheTool(string retract)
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

        IReadOnlyList<ScheduledMove> moves = await bench.RunMoveAsync(retract);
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
    [TestCaseSource(nameof(RetractAliases))]
    public async Task RetractionIgnoresTheExtrusionFactor(string retract)
    {
        await using Bench bench = await StartHomedAsync("M221 S50");

        IReadOnlyList<ScheduledMove> moves = await bench.RunMoveAsync(retract);
        Assert.That(moves.Extrusion(Machines.EDriver), Is.EqualTo(-EMicrosteps(Length)).Within(1e-2f));
    }

    /// <summary>
    /// The retraction and the unretraction are planned with the extruder's acceleration for both ramps, and without
    /// pressure advance
    /// </summary>
    /// <remarks>
    /// Regression: g10-firmware-retract, g11-unretract, m103-retract-legacy and m101-unretract-legacy, whose moves carry
    /// the M201 E acceleration as acceleration and deceleration, and usePressureAdvance clear
    /// </remarks>
    [Category("KnownGap")]
    [TestCaseSource(nameof(EveryCode))]
    public async Task RetractionMovesUseTheExtruderAcceleration(string code, string? retractFirst)
    {
        await using Bench bench = await StartHomedAsync("M207 P0 Z0");
        if (retractFirst is not null)
        {
            await bench.RunMoveAsync(retractFirst);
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

    /// <summary>The hop and the unhop are made at the Z axis's maximum speed</summary>
    /// <remarks>
    /// RetractFilament and doingFirmwareRetraction ask for ImpossiblyHighFeedRate and rely on DDA::InitStandardMove to cap
    /// it at the M203 limits. The hop here is long enough for Z to reach that speed
    /// </remarks>
    [Category("KnownGap")]
    [TestCaseSource(nameof(CodeAliases))]
    public async Task TheHopIsMadeAtTheZSpeedLimit(string retract, string unretract)
    {
        const float hop = 2.0f;
        await using Bench bench = await StartHomedAsync(Invariant($"M207 P0 Z{hop}"));

        IReadOnlyList<ScheduledMove> retraction = await bench.RunMoveAsync(retract);
        IReadOnlyList<ScheduledMove> unretraction = await bench.RunMoveAsync(unretract);
        Assert.Multiple(() =>
        {
            Assert.That(retraction, Has.Count.EqualTo(2), "a retraction, then a hop");
            Assert.That(unretraction, Has.Count.EqualTo(2), "an unhop, then an unretraction");
        });
        Assert.Multiple(() =>
        {
            Assert.That(MoveCapture.MmPerSecond(retraction[1].Header.TopSpeed), Is.EqualTo(Machines.ZSpeed / 60).Within(1e-2f), "the hop");
            Assert.That(MoveCapture.MmPerSecond(unretraction[0].Header.TopSpeed), Is.EqualTo(Machines.ZSpeed / 60).Within(1e-2f), "the unhop");
        });
    }

    /// <summary>A retraction and an unretraction asked to go faster than the extruder's maximum speed are made at that maximum</summary>
    /// <remarks>DDA::InitStandardMove caps the requested speed at the M203 limits of every drive that moves</remarks>
    [Category("KnownGap")]
    [TestCaseSource(nameof(CodeAliases))]
    public async Task RetractionIsCappedAtTheExtruderSpeedLimit(string retract, string unretract)
    {
        const float limit = UnretractSpeed / 2; // mm/s, below both retraction speeds
        await using Bench bench = await StartHomedAsync("M207 P0 Z0", Invariant($"M203 E{limit * 60}"));

        IReadOnlyList<ScheduledMove> retraction = await bench.RunMoveAsync(retract);
        IReadOnlyList<ScheduledMove> unretraction = await bench.RunMoveAsync(unretract);
        Assert.Multiple(() =>
        {
            Assert.That(retraction, Has.Count.EqualTo(1), "one retraction");
            Assert.That(unretraction, Has.Count.EqualTo(1), "one unretraction");
        });
        Assert.Multiple(() =>
        {
            Assert.That(MoveCapture.MmPerSecond(retraction[0].Header.TopSpeed), Is.EqualTo(limit).Within(1e-3f), "the retraction");
            Assert.That(MoveCapture.MmPerSecond(unretraction[0].Header.TopSpeed), Is.EqualTo(limit).Within(1e-3f), "the unretraction");
        });
    }

    /// <summary>Retracting and unretracting leave the feed rate alone, so a G1 without F after them moves at the F before</summary>
    /// <remarks>RetractFilament sets the feed rate of its own moves in ms.raw, not the input's modal feed rate</remarks>
    [TestCaseSource(nameof(CodeAliases))]
    public async Task RetractionLeavesTheFeedRateAlone(string retract, string unretract)
    {
        const float feedRate = 20.0f; // mm/s, neither retraction speed
        await using Bench bench = await StartHomedAsync();
        await bench.RunMoveAsync(Invariant($"G1 X10 F{feedRate * 60}"));
        await bench.RunMoveAsync(retract);
        await bench.RunMoveAsync(unretract);

        IReadOnlyList<ScheduledMove> moves = await bench.RunMoveAsync("G1 X20");
        Assert.That(moves, Has.Count.EqualTo(1), "one move");
        Assert.That(MoveCapture.MmPerSecond(moves[0].Header.TopSpeed), Is.EqualTo(feedRate).Within(1e-3f), "at the F given before the retraction");
    }

    /// <summary>Retracting and unretracting reply nothing</summary>
    /// <remarks>Regression: all four cases reply an empty success</remarks>
    [Category("KnownGap")]
    [TestCaseSource(nameof(EveryCode))]
    public async Task RepliesNothing(string code, string? retractFirst)
    {
        await using Bench bench = await StartHomedAsync();
        if (retractFirst is not null)
        {
            await bench.RunMoveAsync(retractFirst);
        }

        Assert.That(await bench.Host.ExecuteCodeAsync(code), Reply.IsEmpty);
    }

    /// <summary>
    /// move.extruders[0].position follows the retraction and the unretraction: down by the length, then up by the length
    /// and the extra length
    /// </summary>
    /// <remarks>
    /// Regression: g10-firmware-retract, g11-unretract and their M103 and M101 twins, which report it going from 0 to -2
    /// and back
    /// </remarks>
    [Category("KnownGap")]
    [TestCaseSource(nameof(CodeAliases))]
    public async Task RetractionMovesTheExtruderPosition(string retract, string unretract)
    {
        await using Bench bench = await StartHomedAsync();

        await bench.RunMoveAsync(retract);
        double retracted = await ExtruderPositionAsync(bench, -Length);
        await bench.RunMoveAsync(unretract);
        double unretracted = await ExtruderPositionAsync(bench, Extra);
        Assert.Multiple(() =>
        {
            Assert.That(retracted, Is.EqualTo(-Length).Within(1e-3), $"after {retract}");
            Assert.That(unretracted, Is.EqualTo(Extra).Within(1e-3), $"after {unretract}");
        });
    }

    /// <summary>
    /// With absolute extrusion, a retraction and unretraction leave the E coordinate alone, so the next absolute move
    /// extrudes from where the last one stopped
    /// </summary>
    /// <remarks>Special moves bypass the user position; M114 reports E unchanged after G10 and G11</remarks>
    [TestCaseSource(nameof(CodeAliases))]
    public async Task RetractionLeavesTheAbsoluteECoordinateAlone(string retract, string unretract)
    {
        await using Bench bench = await StartHomedAsync("M82", "G92 E10");
        await bench.RunMoveAsync(retract);
        await bench.RunMoveAsync(unretract);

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
    [TestCaseSource(nameof(CodeAliases))]
    public async Task AColdToolIsRetractedWithoutMoving(string retract, string unretract)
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

        IReadOnlyList<ScheduledMove> retraction = await bench.RunMoveAsync(retract);
        (bool retracted, _) = await ToolStateAsync(bench);
        IReadOnlyList<ScheduledMove> unretraction = await bench.RunMoveAsync(unretract);
        Assert.Multiple(async () =>
        {
            Assert.That(retraction.Extrusion(Machines.EDriver), Is.Zero.Within(1e-2f), $"{retract} leaves the extruder still");
            Assert.That(retracted, Is.True, "tools[0].isRetracted is set all the same");
            Assert.That(unretraction.Extrusion(Machines.EDriver), Is.Zero.Within(1e-2f), $"{unretract} leaves the extruder still");
            Assert.That(await ToolStateAsync(bench), Is.EqualTo((false, 0.0f)), "and the tool is no longer retracted");
        });
    }

    /// <summary>G10 with an axis letter, S or R, and no P, is not a retraction</summary>
    /// <remarks>
    /// GCodes2.cpp case 10: any of P, R, S or a visible axis letter makes it SetOrReportOffsets on the current tool.
    /// DSF refuses R and S, which only M568 sets (rrf-differences.md)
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

    #region Unretraction

    /// <summary>
    /// An unretraction lowers Z by the hop first, then extrudes the retraction length and the extra length at the
    /// unretraction speed, in a move of its own, whichever spelling made the retraction
    /// </summary>
    /// <remarks>
    /// RetractFilament queues the unhop and clears actualZHop; doingFirmwareUnRetraction then extrudes length + extra
    /// at unRetractSpeed times the drive count. Regression: g11-unretract and m101-unretract-legacy
    /// </remarks>
    [Category("KnownGap")]
    [Test]
    public async Task UnhopsAndThenUnretracts([ValueSource(nameof(RetractAliases))] string retract, [ValueSource(nameof(UnretractAliases))] string unretract)
    {
        await using Bench bench = await StartHomedAsync();
        await bench.RunMoveAsync(retract);

        IReadOnlyList<ScheduledMove> moves = await bench.RunMoveAsync(unretract);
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

    /// <summary>An unretraction undoes the hop that was capped at the axis limit, not the configured one</summary>
    [Category("KnownGap")]
    [TestCaseSource(nameof(CodeAliases))]
    public async Task UnretractionUndoesTheCappedHop(string retract, string unretract)
    {
        const float headroom = 0.25f;
        await using Bench bench = await StartHomedAsync();
        await bench.Host.ExecuteCodeAsync(Invariant($"G92 Z{Machines.ZMax - headroom}"));
        await bench.RunMoveAsync(retract);

        IReadOnlyList<ScheduledMove> moves = await bench.RunMoveAsync(unretract);
        Assert.That(moves.Steps(Machines.ZDriver), Is.EqualTo(-ZSteps(headroom)));
    }

    /// <summary>An unretraction does nothing when the tool is not retracted</summary>
    /// <remarks>m101-unretract-legacy and g11-unretract retract first because of this</remarks>
    [Category("KnownGap")]
    [TestCaseSource(nameof(UnretractAliases))]
    public async Task UnretractingWhenNotRetractedDoesNothing(string unretract)
    {
        await using Bench bench = await StartHomedAsync();

        string reply = await bench.Host.ExecuteCodeAsync(unretract);
        await bench.Host.ExecuteCodeAsync("M400");
        Assert.Multiple(() =>
        {
            Assert.That(reply, Reply.IsEmpty, $"{unretract} succeeds");
            Assert.That(bench.CanMaster.ScheduledMoves(), Is.Empty, "nothing moves");
        });
    }

    /// <summary>
    /// M207 between a retraction and an unretraction: the unretraction undoes the hop the retraction made, but extrudes
    /// the length and extra length set since
    /// </summary>
    /// <remarks>The unhop uses actualZHop; doingFirmwareUnRetraction reads the tool's settings when it runs</remarks>
    [Category("KnownGap")]
    [TestCaseSource(nameof(CodeAliases))]
    public async Task UnretractionUsesTheHopMadeAndTheCurrentLengths(string retract, string unretract)
    {
        const float newLength = 3.0f, newExtra = 0.0f, newHop = 1.0f;
        await using Bench bench = await StartHomedAsync();
        await bench.RunMoveAsync(retract);
        await bench.Host.ExecuteCodeAsync(Invariant($"M207 P0 S{newLength} R{newExtra} Z{newHop}"));

        IReadOnlyList<ScheduledMove> moves = await bench.RunMoveAsync(unretract);
        Assert.Multiple(() =>
        {
            Assert.That(moves.Steps(Machines.ZDriver), Is.EqualTo(-ZSteps(Hop)), $"Z comes down by the hop {retract} made");
            Assert.That(moves.Extrusion(Machines.EDriver), Is.EqualTo(EMicrosteps(newLength + newExtra)).Within(1e-2f), "the new length + extra is extruded");
        });
    }

    /// <summary>
    /// When Z loses its homing between a retraction and an unretraction, alone or with every other axis, the hop is
    /// dropped: the unretraction only unretracts and Z stays raised
    /// </summary>
    /// <remarks>
    /// GCodes::SetAxisNotHomed (M18 Z) and GCodes::SetAllAxesNotHomed (M18) call Tool::CheckZHopsValid, which zeroes
    /// actualZHop for a tool whose Z axis is no longer homed. This is intended: moving Z to undo a hop on an axis whose
    /// position is no longer known could crash it
    /// </remarks>
    [Category("KnownGap")]
    [TestCaseSource(nameof(CodeAliasesAndUnhoming))]
    public async Task UnretractionDropsTheHopWhenZLostItsHoming(string retract, string unretract, string unhome)
    {
        await using Bench bench = await StartHomedAsync();
        await bench.RunMoveAsync(retract);
        await bench.Host.ExecuteCodeAsync(unhome);
        (_, float hopAfterUnhoming) = await ToolStateAsync(bench);

        IReadOnlyList<ScheduledMove> moves = await bench.RunMoveAsync(unretract);
        Assert.Multiple(() =>
        {
            Assert.That(hopAfterUnhoming, Is.Zero, "tools[0].retraction.actualZHop is cleared when Z is no longer homed");
            Assert.That(moves.Steps(Machines.ZDriver), Is.Zero, $"{unretract} does not move Z");
            Assert.That(moves.Extrusion(Machines.EDriver), Is.EqualTo(EMicrosteps(Length + Extra)).Within(1e-2f), "but still unretracts");
        });
    }

    #endregion

    #region Moves while retracted

    /// <summary>
    /// A travel move while retracted stays at the hop height: it moves X alone, the machine position keeps the hop and
    /// the user position leaves it out
    /// </summary>
    /// <remarks>GCodes::ToolOffsetTransform adds the tool's actualZHop to every Z axis of the tool</remarks>
    [Category("KnownGap")]
    [TestCaseSource(nameof(CodeAliases))]
    public async Task TravelWhileRetractedStaysAtTheHopHeight(string retract, string unretract)
    {
        const float travel = 10.0f;
        await using Bench bench = await StartHomedAsync();
        await bench.RunMoveAsync(retract);

        IReadOnlyList<ScheduledMove> moves = await bench.RunMoveAsync(Invariant($"G1 X{travel} F6000"));
        double machineZ = await MachineZAsync(bench, Hop);
        double userZ = await UserZAsync(bench);
        IReadOnlyList<ScheduledMove> unretraction = await bench.RunMoveAsync(unretract);
        Assert.That(moves, Has.Count.EqualTo(1), "one travel move");
        Assert.Multiple(() =>
        {
            AssertOnly(moves[0], Machines.XDriver, "the travel moves X alone");
            Assert.That(One(moves[0]).Steps(Machines.XDriver), Is.EqualTo((int)(travel * Machines.XyStepsPerMm)), "by the distance asked");
            Assert.That(machineZ, Is.EqualTo(Hop).Within(1e-3), "move.axes[2].machinePosition keeps the hop");
            Assert.That(userZ, Is.Zero.Within(1e-3), "move.axes[2].userPosition leaves it out");
            Assert.That(unretraction.Steps(Machines.ZDriver), Is.EqualTo(-ZSteps(Hop)), $"{unretract} then comes down by the hop");
        });
    }

    /// <summary>
    /// A Z move while retracted goes to the height asked plus the hop, and the unretraction then lowers Z by the hop to
    /// the height asked
    /// </summary>
    /// <remarks>GCodes::ToolOffsetTransform adds actualZHop to the target, so Z moves by the distance asked and keeps the hop</remarks>
    [Category("KnownGap")]
    [TestCaseSource(nameof(CodeAliases))]
    public async Task ZMoveWhileRetractedKeepsTheHop(string retract, string unretract)
    {
        const float height = 5.0f;
        await using Bench bench = await StartHomedAsync();
        await bench.RunMoveAsync(retract);

        IReadOnlyList<ScheduledMove> moves = await bench.RunMoveAsync(Invariant($"G1 Z{height} F600"));
        double machineZ = await MachineZAsync(bench, height + Hop);
        double userZ = await UserZAsync(bench);
        (_, float actualZHop) = await ToolStateAsync(bench);
        IReadOnlyList<ScheduledMove> unretraction = await bench.RunMoveAsync(unretract);
        double machineZAfter = await MachineZAsync(bench, height);
        Assert.Multiple(() =>
        {
            Assert.That(moves.Steps(Machines.ZDriver), Is.EqualTo(ZSteps(height)), "Z moves by the distance asked");
            Assert.That(machineZ, Is.EqualTo(height + Hop).Within(1e-3), "move.axes[2].machinePosition is the height plus the hop");
            Assert.That(userZ, Is.EqualTo(height).Within(1e-3), "move.axes[2].userPosition is the height asked");
            Assert.That(actualZHop, Is.EqualTo(Hop).Within(1e-4f), "tools[0].retraction.actualZHop is unchanged");
            Assert.That(unretraction.Steps(Machines.ZDriver), Is.EqualTo(-ZSteps(Hop)), $"{unretract} comes down by the hop");
            Assert.That(machineZAfter, Is.EqualTo(height).Within(1e-3), "to the height asked");
        });
    }

    #endregion

    #region State and ordering

    /// <summary>
    /// Changing tool while retracted moves the hop into the user position and clears it, and leaves the tool
    /// retracted, so an unretraction afterwards does not unhop
    /// </summary>
    /// <remarks>GCodes4.cpp tool change: currentUserPosition[Z] += GetActualZHop(), then SetActualZHop(0)</remarks>
    [Category("KnownGap")]
    [TestCaseSource(nameof(CodeAliases))]
    public async Task AToolChangeKeepsTheHopInTheUserPosition(string retract, string unretract)
    {
        await using Bench bench = await StartHomedAsync();
        await bench.RunMoveAsync(retract);

        await bench.Host.ExecuteCodeAsync("T-1");
        double userZ = await UserZAsync(bench);
        (bool retracted, float actualZHop) = await ToolStateAsync(bench);
        await bench.Host.ExecuteCodeAsync("T0");
        IReadOnlyList<ScheduledMove> moves = await bench.RunMoveAsync(unretract);
        Assert.Multiple(() =>
        {
            Assert.That(userZ, Is.EqualTo(Hop).Within(1e-3), "the user position gains the hop");
            Assert.That(actualZHop, Is.Zero, "tools[0].retraction.actualZHop is cleared");
            Assert.That(retracted, Is.True, "tools[0].isRetracted stays set");
            Assert.That(moves.Steps(Machines.ZDriver), Is.Zero, $"{unretract} does not unhop");
            Assert.That(moves.Extrusion(Machines.EDriver), Is.EqualTo(EMicrosteps(Length + Extra)).Within(1e-2f), "but unretracts");
        });
    }

    /// <summary>A job that ends with the tool retracted moves the hop into the user position and clears the retraction</summary>
    /// <remarks>GCodes::StopPrint, for every motion system's current tool</remarks>
    [Category("KnownGap")]
    [TestCaseSource(nameof(RetractAliases))]
    public async Task TheEndOfAJobClearsTheRetraction(string retract)
    {
        await using Bench bench = await Bench.With(Machines.Xyze, Machines.OneTool, Retraction, Machines.Xyze.Homed)
                                             .WithSd(sd => sd.WriteGCode("job.gcode", $"{retract}\n"))
                                             .StartAsync();

        await RunJobAsync(bench);
        Assert.Multiple(async () =>
        {
            Assert.That(bench.CanMaster.ScheduledSteps(Machines.ZDriver), Is.EqualTo(ZSteps(Hop)), "the job hopped");
            Assert.That(await ToolStateAsync(bench), Is.EqualTo((false, 0.0f)), "the tool is no longer retracted and has no hop");
            Assert.That(await UserZAsync(bench), Is.EqualTo(Hop).Within(1e-3), "the user position gains the hop");
        });
    }

    /// <summary>A retraction does nothing for an object that has been cancelled</summary>
    /// <remarks>RetractFilament returns at once when MovementState::IsCurrentObjectCancelled</remarks>
    [Category("KnownGap")]
    [TestCaseSource(nameof(RetractAliases))]
    public async Task RetractingForACancelledObjectDoesNothing(string retract)
    {
        await using Bench bench = await StartHomedAsync();
        await bench.Host.ExecuteCodeAsync("M486 S0");
        await bench.Host.ExecuteCodeAsync("M486 C");

        IReadOnlyList<ScheduledMove> cancelled = await bench.RunMoveAsync(retract);
        (bool retracted, _) = await ToolStateAsync(bench);
        await bench.Host.ExecuteCodeAsync("M486 S1");
        IReadOnlyList<ScheduledMove> next = await bench.RunMoveAsync(retract);
        Assert.Multiple(() =>
        {
            Assert.That(cancelled, Is.Empty, "nothing moves for the cancelled object");
            Assert.That(retracted, Is.False, "and the tool is not retracted");
            Assert.That(next.Extrusion(Machines.EDriver), Is.EqualTo(-EMicrosteps(Length)).Within(1e-2f), "the next object retracts");
        });
    }

    /// <summary>
    /// An unretraction does nothing for an object that has been cancelled, so the tool stays retracted and hopped until
    /// the next object unretracts it
    /// </summary>
    /// <remarks>RetractFilament returns at once when MovementState::IsCurrentObjectCancelled</remarks>
    [Category("KnownGap")]
    [TestCaseSource(nameof(CodeAliases))]
    public async Task UnretractingForACancelledObjectDoesNothing(string retract, string unretract)
    {
        await using Bench bench = await StartHomedAsync();
        await bench.Host.ExecuteCodeAsync("M486 S0");
        await bench.RunMoveAsync(retract);
        await bench.Host.ExecuteCodeAsync("M486 S1");
        await bench.Host.ExecuteCodeAsync("M486 C");

        IReadOnlyList<ScheduledMove> cancelled = await bench.RunMoveAsync(unretract);
        (bool Retracted, float ActualZHop) stateWhileCancelled = await ToolStateAsync(bench);
        await bench.Host.ExecuteCodeAsync("M486 S2");
        IReadOnlyList<ScheduledMove> next = await bench.RunMoveAsync(unretract);
        Assert.Multiple(() =>
        {
            Assert.That(cancelled, Is.Empty, "nothing moves for the cancelled object");
            Assert.That(stateWhileCancelled, Is.EqualTo((true, Hop)), "and the tool stays retracted and hopped");
            Assert.That(next.Steps(Machines.ZDriver), Is.EqualTo(-ZSteps(Hop)), "the next object unhops");
            Assert.That(next.Extrusion(Machines.EDriver), Is.EqualTo(EMicrosteps(Length + Extra)).Within(1e-2f), "and unretracts");
        });
    }

    /// <summary>
    /// A pause while retracted keeps the retraction: the restore point is the user position without the hop, the tool
    /// stays retracted and hopped while paused, and the unretraction after the resume undoes both
    /// </summary>
    /// <remarks>Neither DoSynchronousPause nor the resume touches the tool's retraction</remarks>
    [Category("KnownGap")]
    [TestCaseSource(nameof(CodeAliases))]
    public async Task APauseWhileRetractedKeepsTheRetraction(string retract, string unretract)
    {
        await using Bench bench = await Bench.With(Machines.Xyze, Machines.OneTool, Retraction, JobMacros.Instrumented, Machines.Xyze.Homed)
                                             .WithSd(sd => sd.WriteGCode("job.gcode", $"{retract}\nM226\n{unretract}\n"))
                                             .StartAsync();

        await bench.Host.ExecuteCodeAsync("M32 \"0:/gcodes/job.gcode\"");
        await bench.Host.WaitForStatusAsync(MachineStatus.Paused);
        (bool retracted, float actualZHop) = await ToolStateAsync(bench);
        double restoreZ = await bench.Host.ReadModelAsync(model =>
            model.Move.MotionSystems[0].RestorePoints[1].Coords is { Count: > ZAxis } coords ? coords[ZAxis] : double.NaN);
        await bench.Host.ExecuteCodeAsync("M24");
        await bench.Host.WaitForStatusAsync(MachineStatus.Idle);
        Assert.Multiple(async () =>
        {
            Assert.That(retracted, Is.True, "tools[0].isRetracted while paused");
            Assert.That(actualZHop, Is.EqualTo(Hop).Within(1e-4f), "tools[0].retraction.actualZHop while paused");
            Assert.That(restoreZ, Is.Zero.Within(1e-3), "the restore point's Z is the user position, without the hop");
            Assert.That(bench.CanMaster.ScheduledSteps(Machines.ZDriver), Is.Zero, $"{unretract} undoes the hop made before the pause");
            Assert.That(bench.CanMaster.ScheduledExtrusion(Machines.EDriver), Is.EqualTo(EMicrosteps(Extra)).Within(1e-2f), "one retraction and one unretraction");
            Assert.That(await ToolStateAsync(bench), Is.EqualTo((false, 0.0f)), "the tool ends unretracted");
        });
    }

    /// <summary>
    /// A pause asked for while the retraction moves does not stop between the retraction and its hop: the hop is made
    /// before the machine pauses, and the resume does not retract again
    /// </summary>
    /// <remarks>
    /// RetractFilament holds the movement lock until doingFirmwareRetraction has queued the hop, so DoAsynchronousPause
    /// cannot start before then, and both moves have canPauseAfter clear, so DDARing::PauseMoves runs them out. The
    /// retraction is slowed to RRF's MinRetractSpeed so that the pause arrives while it moves
    /// </remarks>
    [Category("KnownGap")]
    [TestCaseSource(nameof(RetractAliases))]
    public async Task APauseDuringTheRetractionWaitsForTheHop(string retract)
    {
        const float slowSpeed = 1.0f, travel = 10.0f; // mm/s, mm
        await using Bench bench = await Bench.With(Machines.Xyze, Machines.OneTool, Retraction, Invariant($"M207 P0 F{slowSpeed * 60}"),
                                                   JobMacros.Instrumented, Machines.Xyze.Homed)
                                             .WithSd(sd => sd.WriteGCode("job.gcode", Invariant($"{retract}\nG1 X{travel} F6000\n")))
                                             .StartAsync();

        await bench.Host.ExecuteCodeAsync("M32 \"0:/gcodes/job.gcode\"");
        await bench.CanMaster.WaitForSbcPacketAsync(SbcRequest.ScheduleMove);
        await bench.Host.ExecuteCodeAsync("M25");
        await bench.Host.WaitForStatusAsync(MachineStatus.Paused);
        int zStepsWhilePaused = bench.CanMaster.ScheduledSteps(Machines.ZDriver);
        (bool Retracted, float ActualZHop) stateWhilePaused = await ToolStateAsync(bench);
        await bench.Host.ExecuteCodeAsync("M24");
        await bench.Host.WaitForStatusAsync(MachineStatus.Idle);
        Assert.Multiple(() =>
        {
            Assert.That(zStepsWhilePaused, Is.EqualTo(ZSteps(Hop)), "Z had hopped before the machine paused");
            Assert.That(stateWhilePaused, Is.EqualTo((true, Hop)), "the tool is retracted and hopped while paused");
            Assert.That(bench.CanMaster.ScheduledExtrusion(Machines.EDriver), Is.EqualTo(-EMicrosteps(Length)).Within(1e-2f), "the resume does not retract again");
            Assert.That(bench.CanMaster.ScheduledSteps(Machines.XDriver), Is.EqualTo((int)(travel * Machines.XyStepsPerMm)), "and the travel after it completes");
        });
    }

    /// <summary>A retraction waits for the movement lock another channel holds</summary>
    /// <remarks>RetractFilament takes LockMovement before queuing its moves, and returns notFinished until it has it</remarks>
    [Category("KnownGap")]
    [TestCaseSource(nameof(RetractAliases))]
    public async Task RetractingWaitsForTheMovementLock(string retract)
    {
        using SteppedTimeline timeline = new();
        await using Bench bench = await Bench.With(Machines.Xyze, Machines.OneTool, Retraction, Machines.Xyze.Homed)
                                             .SteppedBy(timeline)
                                             .StartAsync();

        await timeline.WhileRunningAsync(() => bench.Host.ExecuteCodeAsync("G90"));
        await bench.Host.ExecuteCodeAsync("G1 X20 F600", CodeChannel.Daemon);
        Task<string> standstill = bench.Host.ExecuteCodeAsync("M400", CodeChannel.Daemon);
        await Task.Delay(Settle);
        Task<string> retraction = bench.Host.ExecuteCodeAsync(retract);
        await Task.Delay(Settle);
        bool retractedEarly = retraction.IsCompleted;
        float extrusionEarly = bench.CanMaster.ScheduledExtrusion(Machines.EDriver);

        await timeline.WhileRunningAsync(() => standstill);
        await timeline.WhileRunningAsync(() => retraction);
        Assert.Multiple(() =>
        {
            Assert.That(retractedEarly, Is.False, $"{retract} waits while the daemon's M400 holds the movement lock");
            Assert.That(extrusionEarly, Is.Zero.Within(1e-2f), "and queues nothing meanwhile");
        });
    }

    /// <summary>
    /// In a file, M207 between a retraction and an unretraction changes the unretraction but not the retraction before it
    /// </summary>
    [Category("KnownGap")]
    [TestCaseSource(nameof(CodeAliases))]
    public async Task M207InAFileTakesEffectInOrder(string retract, string unretract)
    {
        const float newLength = 5.0f;
        await using Bench bench = await Bench.With(Machines.Xyze, Machines.OneTool, Retraction, Machines.Xyze.Homed)
                                             .WithSd(sd => sd.WriteGCode("job.gcode", Invariant($"{retract}\nM207 P0 S{newLength} R0\n{unretract}\n")))
                                             .StartAsync();

        await RunJobAsync(bench);
        float[] extrusions = bench.CanMaster.ScheduledMoves()
                                  .Select(move => move.DriverFor(Machines.DriverBoard, Machines.EDriver)?.Extrusion ?? 0.0f)
                                  .Where(extrusion => extrusion != 0.0f)
                                  .ToArray();
        Assert.That(extrusions, Is.EqualTo(new[] { -EMicrosteps(Length), EMicrosteps(newLength) }).Within(1e-2f),
                    $"{retract} retracts the old length and {unretract} unretracts the new one");
    }

    #endregion
}
