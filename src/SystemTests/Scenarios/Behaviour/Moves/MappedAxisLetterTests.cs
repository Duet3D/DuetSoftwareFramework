using System.Threading.Tasks;
using NUnit.Framework;
using SystemTests.Scenarios.Codes.Probes;
using static System.FormattableString;

namespace SystemTests.Scenarios.Behaviour.Moves;

/// <summary>
/// While the selected tool maps X, Y or Z onto another axis, that axis is moved by the letter mapped onto it and not by
/// its own, except by the codes that move its motor alone
/// </summary>
/// <remarks>
/// RepRapFirmware takes a mapped axis' position from its own letter as well as from the letter mapped onto it
/// (<see href="https://github.com/Duet3D/RepRapFirmware/blob/25ec27aec3420b730b2f558aa0564a40247503d2/src/GCodes/GCodes.cpp#L2633">GCodes::DoStraightMove</see>
/// passes the axes the code names to ToolOffsetTransform), so the two letters ask for different positions of one
/// carriage. G92 and G38.2 to G38.5 follow the same rule in <c>G92Tests</c> and <c>G38Tests</c>
/// </remarks>
[TestFixture]
[GCode("G0", "G1", "G2", "G3", "G28")]
public class MappedAxisLetterTests : BenchFixture
{
    /// <summary>The machine positions of X, Y, Z and U that <see cref="Start"/> sets</summary>
    private static readonly double[] StartPositions = [50.0, 10.0, 30.0, 40.0];

    /// <summary>Where every scenario starts, set before the tool is selected: X and U apart, and nothing at 0</summary>
    private static readonly string Start = Invariant($"G92 X{StartPositions[0]} Y{StartPositions[1]} Z{StartPositions[2]} U{StartPositions[Machines.UAxis]}");

    /// <summary>The steps U takes from where <see cref="Start"/> puts it to 30</summary>
    private const int StepsTo30 = -10 * (int)Machines.XyStepsPerMm;

    /// <summary>
    /// A move that names an axis the tool maps a letter onto is refused whole, saying which letter to use: nothing moves
    /// and no axis' position changes
    /// </summary>
    /// <remarks>
    /// On the emulation bench, RRF accepts all of these. With "M563 P0 X3", "G1 X40 U30" moves U to 30 and ignores X. With
    /// "M563 P0 X0:3", "G1 U60" moves U alone, and the next move of Y moves U again. DSF refuses them, because the letter
    /// mapped onto the axis decides where it is (<see href="https://github.com/Duet3D/RepRapFirmware/issues/1386">RepRapFirmware#1386</see>, DECISIONS.md 29)
    /// </remarks>
    [TestCase("X3", "G0 U30 F6000", 'X')]
    [TestCase("X3", "G1 U30 F6000", 'X')]
    [TestCase("Y3", "G1 U30 F6000", 'Y')]
    [TestCase("Z3", "G1 U30 F600", 'Z')]
    [TestCase("X0:3", "G1 U30 F6000", 'X')]
    [TestCase("X3", "G1 X40 U30 F6000", 'X', Description = "named with the letter that controls it")]
    [TestCase("X3", "G1 Y20 U30 F6000", 'X', Description = "named with another axis")]
    [RrfDifference]
    public async Task AMoveNamingAMappedAxisIsRefused(string map, string code, char mappedBy)
    {
        await using Bench bench = await Bench.StartAsync(Machines.Xyzu, Start, Machines.ToolMapping(map));

        await AssertRefusedAsync(bench, code, mappedBy);
    }

    /// <summary>An arc that names an axis the tool maps a letter onto is refused whole, as a straight move is</summary>
    /// <remarks>
    /// On the emulation bench, RRF accepts it: with "M563 P0 X3", "G2 X60 Y20 I10 J0 U30" runs the arc with U following X
    /// and then jumps U back in the last segment. DSF refuses it, because the letter mapped onto the axis decides where it is
    /// (<see href="https://github.com/Duet3D/RepRapFirmware/issues/1386">RepRapFirmware#1386</see>, DECISIONS.md 29)
    /// </remarks>
    [TestCase("G2 X60 Y20 I10 J0 U30 F6000")]
    [TestCase("G3 X60 Y20 I0 J10 U30 F6000")]
    [RrfDifference]
    [Category("KnownGap")]
    public async Task AnArcNamingAMappedAxisIsRefused(string code)
    {
        await using Bench bench = await Bench.StartAsync(Machines.Xyzu, Start, Machines.ToolMapping("X3"));

        await AssertRefusedAsync(bench, code, mappedBy: 'X');
    }

    /// <summary>A relative move that names an axis the tool maps a letter onto is refused as an absolute one is</summary>
    /// <remarks>
    /// RRF accepts "G1 U" after G91 as it does after G90
    /// (<see href="https://github.com/Duet3D/RepRapFirmware/blob/25ec27aec3420b730b2f558aa0564a40247503d2/src/GCodes/GCodes.cpp#L2429-L2432">GCodes::DoStraightMove</see>), and moves U from
    /// its own user position. DSF refuses it, because the letter mapped onto the axis decides where it is
    /// (<see href="https://github.com/Duet3D/RepRapFirmware/issues/1386">RepRapFirmware#1386</see>, DECISIONS.md 29).
    /// G53 has no effect under G91, so the absolute G53 move's exemption (DECISIONS.md 33) does not apply
    /// </remarks>
    /// <param name="code">The relative move</param>
    [TestCase("G1 U5 F6000")]
    [TestCase("G53 G1 U5 F6000", Description = "G53 has no effect under G91")]
    [RrfDifference]
    public async Task ARelativeMoveNamingAMappedAxisIsRefused(string code)
    {
        await using Bench bench = await Bench.StartAsync(Machines.Xyzu, Start, Machines.ToolMapping("X3"));
        await bench.Host.ExecuteCodeAsync("G91");

        await AssertRefusedAsync(bench, code, mappedBy: 'X');
    }

    /// <summary>G1 H2 moves the motor of an axis by its own letter whatever the tool maps onto it, as parking a carriage does</summary>
    /// <remarks>
    /// RRF's moves of a type other than 0 bypass the user position
    /// (<see href="https://github.com/Duet3D/RepRapFirmware/blob/25ec27aec3420b730b2f558aa0564a40247503d2/src/GCodes/GCodes.cpp#L2411-L2422">GCodes::DoStraightMove</see>); on the
    /// emulation bench, with "M563 P0 X3" selected, "G1 H2 U60" from 50 moves U by 10 mm
    /// </remarks>
    [TestCase("X3")]
    [TestCase("X0:3")]
    public async Task AMotorMoveOfAMappedAxisIsAccepted(string map)
    {
        await using Bench bench = await Bench.StartAsync(Machines.Xyzu, Start, Machines.ToolMapping(map));

        Assert.That(await bench.Host.ExecuteCodeAsync("G1 H2 U30 F6000"), Reply.IsEmpty);
        await bench.Host.ExecuteCodeAsync("M400");

        Assert.Multiple(() =>
        {
            Assert.That(bench.CanMaster.ScheduledSteps(Machines.UDriver), Is.EqualTo(StepsTo30), "U moves from 40 to 30");
            Assert.That(bench.CanMaster.ScheduledSteps(Machines.XDriver), Is.Zero, "X does not move");
        });
    }

    /// <summary>G28 homes an axis by its own letter whatever the tool maps onto it, as does the G1 H1 its macro runs</summary>
    /// <remarks>
    /// On the emulation bench, with "M563 P0 X3" selected, RRF's "G28 U" runs homeu.g, whose "G1 H1 U-5" moves U by 5 mm
    /// </remarks>
    [Test]
    public async Task AMappedAxisIsHomedByItsOwnLetter()
    {
        await using Bench bench = await Bench.With(Machines.Xyzu, $"M574 U1 S1 P\"{Expansion.GpioIn(Machines.DriverBoard, 0)}\"", Machines.ToolMapping("X3"))
                                             .WithSd(sd => sd.WriteSys("homeu.g", "G91\nG1 H1 U-250 F3000\nG90\n"))
                                             .StartAsync();

        Task<string> home = bench.Host.ExecuteCodeAsync("G28 U");
        (uint MoveId, (byte Board, byte Driver)[] Drivers) move =
            await ProbeSetup.WaitForArmedMoveAsync(bench.CanMaster, 0, "the G1 H1 move arriving armed on the endstop");
        ProbeSetup.StopMove(bench.CanMaster, move);

        Assert.Multiple(async () =>
        {
            Assert.That(await home, Reply.IsEmpty);
            Assert.That(move.Drivers, Is.EqualTo(new[] { (Machines.DriverBoard, Machines.UDriver) }), "the homing move arms U's driver");
            Assert.That(await bench.Host.ReadAxisAsync('U', axis => axis.Homed), Is.True, "U is homed");
            Assert.That(await bench.Host.ReadAxisAsync('X', axis => axis.Homed), Is.False, "X is not");
        });
    }

    /// <summary>With no tool, or one that does not map a letter onto U, U is moved by its own letter</summary>
    [TestCase("T-1")]
    [TestCase("M563 P1 S\"plain\"\nT1")]
    public async Task AnAxisNotMappedIsMovedByItsOwnLetter(string select)
    {
        await using Bench bench = await Bench.StartAsync(Machines.Xyzu, Start, Machines.ToolMapping("X3"), select);

        Assert.That(await bench.Host.ExecuteCodeAsync("G1 U30 F6000"), Reply.IsEmpty);
        await bench.Host.ExecuteCodeAsync("M400");

        Assert.That(bench.CanMaster.ScheduledSteps(Machines.UDriver), Is.EqualTo(StepsTo30), "U moves from 40 to 30");
    }

    /// <summary>Check that a code naming U is refused because of the tool's map, and that it moves and changes nothing</summary>
    private static async Task AssertRefusedAsync(Bench bench, string code, char mappedBy)
    {
        // The model reports the start's machine positions some time after the step positions
        for (int axis = 0; axis < StartPositions.Length; axis++)
        {
            await bench.WaitForMachinePositionAsync(axis, StartPositions[axis]);
        }
        string[] before = await bench.Host.AxisStatesAsync();

        string reply = await bench.Host.ExecuteCodeAsync(code);
        await bench.Host.ExecuteCodeAsync("M400");

        Assert.Multiple(async () =>
        {
            Assert.That(reply, Reply.IsError(CodeErrors.AxisIsMapped('U', mappedBy, tool: 0)), code);
            Assert.That(bench.CanMaster.ScheduledMoves(), Is.Empty, $"{code} moves nothing");
            Assert.That(await bench.Host.AxisStatesAsync(), Is.EqualTo(before), "no axis changes");
        });
    }
}
