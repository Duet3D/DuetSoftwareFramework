using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using DuetControlServer.Heat;
using DuetControlServer.Link.Protocol.CanMessages;
using DuetControlServer.Link.Protocol.Shared;
using DuetAPI.ObjectModel;
using NUnit.Framework;

namespace SystemTests.Scenarios.Codes.Modes;

/// <summary>M450 to M453, the machine mode, and what M3, M4 and M5 do in laser mode</summary>
[TestFixture]
[GCode("M450", "M451", "M452", "M453", "M3", "M4", "M5")]
public class M450ToM453Tests : BenchFixture
{
    /// <summary>
    /// M451 and M453 switch state.machineMode between FFF and CNC, and M450 reports the mode in
    /// RepRapFirmware's format
    /// </summary>
    /// <remarks>
    /// The M450, M451 and M453 cases in GCodes2.cpp set machineType, reported through
    /// GCodes::GetMachineModeString (GCodes.cpp) as "FFF"/"CNC"/"Laser"; M450's reply is
    /// "PrinterMode:%s"
    /// </remarks>
    [Test]
    public async Task MachineModeCodesSwitchAndReport()
    {
        await using Bench bench = await Bench.StartAsync();
        DcsTestHost host = bench.Host;

        Assert.Multiple(async () =>
        {
            Assert.That(await host.ReadModelAsync(model => model.State.MachineMode), Is.EqualTo(MachineMode.FFF), "the machine starts in FFF mode (RRF MachineType::fff default)");
            Assert.That(await host.ExecuteCodeAsync("M450"), Reply.IsSuccess("PrinterMode:FFF"), "M450 reports the mode (RRF GCodes2.cpp M450 case)");
        });

        await host.ExecuteCodeAsync("M453");
        Assert.Multiple(async () =>
        {
            Assert.That(await host.ReadModelAsync(model => model.State.MachineMode), Is.EqualTo(MachineMode.CNC), "M453 sets state.machineMode to CNC (RRF GCodes2.cpp M453 case)");
            Assert.That(await host.ExecuteCodeAsync("M450"), Reply.IsSuccess("PrinterMode:CNC"), "M450 reports the new mode (RRF GCodes2.cpp M450 case)");
        });

        await host.ExecuteCodeAsync("M451");
        Assert.That(await host.ReadModelAsync(model => model.State.MachineMode), Is.EqualTo(MachineMode.FFF),
                    "M451 sets state.machineMode back to FFF (RRF GCodes2.cpp M451 case)");
    }

    /// <summary>
    /// In laser mode M3 S sets the beam power for subsequent moves rather than driving a spindle:
    /// state.laserPwm changes only when a move is built, and M5 turns the beam off
    /// </summary>
    /// <remarks>
    /// The M452 case in GCodes2.cpp (S1 makes the power sticky across moves); the laser branch of
    /// the M3/M5 cases stores the power in the movement state's laser pixel data, and
    /// DoStraightMove copies it into the move (GCodes.cpp), where state.laserPwm reads it scaled
    /// to 0..1 (GCodes::GetLaserPwm, GCodes.h, and RepRap.cpp state table)
    /// </remarks>
    [Category("KnownGap")]
    [Test]
    public async Task LaserModeAppliesM3PowerToMoves()
    {
        await using Bench bench = await Bench.StartAsync(Machines.Xye);
        DcsTestHost host = bench.Host;

        await host.ExecuteCodeAsync("M452 S1");
        Assert.Multiple(async () =>
        {
            Assert.That(await host.ReadModelAsync(model => model.State.MachineMode), Is.EqualTo(MachineMode.Laser), "M452 sets state.machineMode to Laser (RRF GCodes2.cpp M452 case)");
            Assert.That(await host.ReadNumberAsync(model => model.State.LaserPwm), Is.EqualTo(0).Within(1e-3), "laser mode starts with the beam off (RRF GCodes::GetLaserPwm)");
        });

        await host.ExecuteCodeAsync("M3 S255");
        Assert.That(await host.ReadNumberAsync(model => model.State.LaserPwm), Is.EqualTo(0).Within(1e-3),
                    "M3 S alone does not fire the beam; the power applies to moves (RRF M3 laser branch, DoStraightMove)");

        await host.ExecuteCodeAsync("G91");
        await host.ExecuteCodeAsync("G1 X1 F6000");
        Assert.That(await host.SettledNumberAsync(model => model.State.LaserPwm, 1), Is.EqualTo(1).Within(1e-3),
                    "the move carries M3's sticky power, 255 of 255 (RRF DoStraightMove, GCodes::GetLaserPwm)");

        await host.ExecuteCodeAsync("M5");
        await host.ExecuteCodeAsync("G1 X1 F6000");
        Assert.That(await host.SettledNumberAsync(model => model.State.LaserPwm, 0), Is.EqualTo(0).Within(1e-3),
                    "M5 clears the laser power for later moves (RRF M5 laser branch)");
    }

    /// <summary>M453 with S, the spindle form RRF retired, switches to CNC mode and is then refused</summary>
    /// <remarks>
    /// The M453 case in GCodes2.cpp sets machineType to cnc before it looks at S ("switch to CNC
    /// mode even if the spindle parameter is bad"), then replies "Spindle management has been moved
    /// to M950" as an error
    /// </remarks>
    [Category("KnownGap")]
    [Test]
    public async Task M453WithSIsRefusedAfterSwitchingToCnc()
    {
        await using Bench bench = await Bench.StartAsync();

        string reply = await bench.Host.ExecuteCodeAsync("M453 S1");
        Assert.Multiple(async () =>
        {
            Assert.That(reply, Reply.IsError("Spindle management has been moved to M950"));
            Assert.That(await bench.Host.ReadModelAsync(model => model.State.MachineMode), Is.EqualTo(MachineMode.CNC),
                        "the mode is switched before S is refused");
        });
    }

    /// <summary>Spindle 0 on board 1, running forward at 5000 RPM, and then laser mode</summary>
    private static readonly string RunningSpindleThenLaser = $"""
        M950 R0 C"{Expansion.Out(Machines.DriverBoard, 6)}"
        M453
        M3 P0 S5000
        M452
        """;

    /// <summary>Assert that spindle 0 is still running forward at 5000 RPM and nothing reached the bus</summary>
    private static void AssertSpindleUntouched(Bench bench, Spindle? spindle)
        => Assert.Multiple(() =>
        {
            Assert.That(spindle!.State, Is.EqualTo(SpindleState.Forward), "spindles[0].state is untouched");
            Assert.That(spindle!.Current, Is.EqualTo(5000), "spindles[0].current is untouched");
            Assert.That(spindle!.Active, Is.EqualTo(5000), "spindles[0].active is untouched");
            Assert.That(bench.CanMaster.CanMessages(), Is.Empty, "no spindle output is written");
        });

    /// <summary>
    /// In laser mode M4, and M3 without S, are refused as not supported in the mode, and do not
    /// drive a configured spindle
    /// </summary>
    /// <remarks>
    /// The M3/M4 case in GCodes2.cpp, laser branch: anything but <c>code == 3 &amp;&amp; gb.Seen('S')</c>
    /// returns GCodeResult::notSupportedInCurrentMode, which GCodes::HandleReply words as "Command is
    /// not supported in machine mode Laser"
    /// </remarks>
    [Category("KnownGap")]
    [TestCase("M4 S100")]
    [TestCase("M4")]
    [TestCase("M4 P0")]
    [TestCase("M3")]
    [TestCase("M3 P0")]
    public async Task InLaserModeSpindleFormsOfM3AndM4AreRefused(string code)
    {
        await using Bench bench = await Bench.StartAsync(RunningSpindleThenLaser);

        Assert.That(await bench.Host.ExecuteCodeAsync(code), Reply.IsError($"{CodeErrors.NotSupported} in machine mode Laser"));
        AssertSpindleUntouched(bench, await bench.Host.ReadModelAsync(model => model.Spindles[0]));
    }

    /// <summary>In laser mode M3 S sets the laser power, S0 included, and leaves a configured spindle alone</summary>
    /// <remarks>
    /// The M3 case in GCodes2.cpp, laser branch: M3 with S stores the power in the movement state's
    /// laser pixel data and returns ok, without reaching any spindle
    /// </remarks>
    [Category("KnownGap")]
    [TestCase("M3 S0")]
    [TestCase("M3 S255")]
    [TestCase("M3 P0 S0")]
    public async Task InLaserModeM3SSetsTheLaserPowerAndLeavesTheSpindle(string code)
    {
        await using Bench bench = await Bench.StartAsync(RunningSpindleThenLaser);

        Assert.That(await bench.Host.ExecuteCodeAsync(code), Reply.IsEmpty);
        AssertSpindleUntouched(bench, await bench.Host.ReadModelAsync(model => model.Spindles[0]));
    }

    /// <summary>In laser mode M5 turns the laser off and leaves a configured spindle running, with or without P</summary>
    /// <remarks>The M5 case in GCodes2.cpp, laser branch: it clears the laser pixel data and reaches no spindle</remarks>
    [Category("KnownGap")]
    [TestCase("M5")]
    [TestCase("M5 P0")]
    public async Task InLaserModeM5LeavesTheSpindleRunning(string code)
    {
        await using Bench bench = await Bench.StartAsync(RunningSpindleThenLaser);

        Assert.That(await bench.Host.ExecuteCodeAsync(code), Reply.IsEmpty);
        AssertSpindleUntouched(bench, await bench.Host.ReadModelAsync(model => model.Spindles[0]));
    }
}
