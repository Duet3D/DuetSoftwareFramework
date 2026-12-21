using System;
using System.Globalization;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using DuetAPI;
using DuetAPI.ObjectModel;
using NUnit.Framework;
using static SystemTests.Scenarios.Codes.Probes.ProbeSetup;

namespace SystemTests.Scenarios.Codes.Motion;

/// <summary>G0 and G1: the channel's feed rate and user position</summary>
[TestFixture]
[GCode("G0", "G1")]
public class G0G1Tests : BenchFixture
{
    /// <summary>
    /// G0 and G1 update the channel's feed rate from F and move the user position to the
    /// commanded coordinates
    /// </summary>
    /// <remarks>
    /// RRF GCodes.cpp LoadFeedrateFromGCode keeps the raw F value in the GCodeBuffer
    /// ("we now keep the raw value ... as we don't know whether to convert from inches yet"),
    /// GCodeMachineState.cpp initialises feedRate to DefaultFeedRate (3000 mm/min,
    /// Configuration.h), and Move.cpp reports userPosition from GetUserCoordinate and
    /// machinePosition from LiveMachineCoordinate
    /// </remarks>
    [Test]
    public async Task G0AndG1SetFeedRateAndUserPosition()
    {
        await using Bench bench = await Bench.StartAsync(Machines.Xye);
        int http = await bench.Host.InputIndexAsync();

        InputChannel? httpChannel = await bench.Host.ReadModelAsync(model => model.Inputs[http]);
        Axis axis0 = await bench.Host.ReadModelAsync(model => model.Move.Axes[0]);
        Axis axis1 = await bench.Host.ReadModelAsync(model => model.Move.Axes[1]);

        Assert.That(httpChannel?.FeedRate, Is.EqualTo(3000.0).Within(1e-3),
                    "the initial inputs[].feedRate is DefaultFeedRate, 3000 mm/min (RRF GCodeMachineState.cpp, Configuration.h)");

        await bench.Host.ExecuteCodeAsync("G1 X10 Y5 F1200");
        await bench.Host.ExecuteCodeAsync("M400");
        Assert.Multiple(() =>
        {
            Assert.That(httpChannel?.FeedRate, Is.EqualTo(1200.0).Within(1e-3),
                        "G1 F sets inputs[].feedRate to the raw F value (RRF GCodes.cpp LoadFeedrateFromGCode)");
            Assert.That(axis0.UserPosition, Is.EqualTo(10.0).Within(1e-3),
                        "G1 X10 sets move.axes[0].userPosition (RRF Move.cpp userPosition)");
            Assert.That(axis1.UserPosition, Is.EqualTo(5.0).Within(1e-3),
                        "G1 Y5 sets move.axes[1].userPosition (RRF Move.cpp userPosition)");
        });
        await bench.WaitForMachinePositionAsync(0, 10.0);

        await bench.Host.ExecuteCodeAsync("G0 X20 F2400");
        await bench.Host.ExecuteCodeAsync("M400");
        Assert.Multiple(() =>
        {
            Assert.That(httpChannel?.FeedRate, Is.EqualTo(2400.0).Within(1e-3),
                        "G0 F sets inputs[].feedRate to the raw F value (RRF GCodes.cpp LoadFeedrateFromGCode)");
            Assert.That(axis0.UserPosition, Is.EqualTo(20.0).Within(1e-3),
                        "G0 X20 sets move.axes[0].userPosition (RRF Move.cpp userPosition)");
        });
    }

    /// <summary>X limited to 50 from config.g, with M564 S1 and a low-end X endstop</summary>
    private static readonly string HeldTo50 = XEndstopLine + "\nM208 X0:50\nM564 S1 H0";

    /// <summary>With the limits of <see cref="HeldTo50"/>, an ordinary move to X100 is refused</summary>
    /// <remarks>
    /// The other half of <see cref="AnHMoveIsNotHeldToTheLimits"/>: the limits are in force. Seen on the emulation bench:
    /// G1 X100 is "target position outside machine limits" and X stays at 0
    /// </remarks>
    [Test]
    public async Task WithoutHAMovePastTheLimitIsRefused()
    {
        await using Bench bench = await Bench.StartAsync(Machines.Xyz, HeldTo50, Machines.Xyz.Homed);

        string reply = await bench.Host.ExecuteCodeAsync("G1 X100 F6000");
        await bench.Host.ExecuteCodeAsync("M400");

        Assert.Multiple(async () =>
        {
            Assert.That(reply, Reply.IsError());
            Assert.That(await bench.Host.SettledNumberAsync(model => model.Move.Axes[0].MachinePosition, 0.0, 1e-3),
                        Is.EqualTo(0.0).Within(1e-3), "X did not move");
        });
    }

    /// <summary>A G1 H move is not held to the M208 limits, even on a homed axis with M564 S1</summary>
    /// <remarks>
    /// RRF truth (GCodes.cpp, 3.7-dev): DoStraightMove limits the position only for an ordinary move (moveType 0); H1 and H4
    /// stop on an endstop, H3 measures an axis against one, and H2 drives the motors as they are, and all of them may run
    /// past the limits, as homing needs. Seen on the emulation bench: with X homed by G92, M564 S1, M208 X0:50 and a low-end
    /// X endstop that does not trigger, G1 H1, H2, H3 and H4 X100 each reach X100
    /// </remarks>
    [TestCase("H1")]
    [TestCase("H2")]
    [TestCase("H3")]
    [TestCase("H4")]
    public async Task AnHMoveIsNotHeldToTheLimits(string h)
    {
        await using Bench bench = await Bench.StartAsync(Machines.Xyz, HeldTo50, Machines.Xyz.Homed);

        string reply = await bench.Host.ExecuteCodeAsync($"G1 {h} X100 F6000");
        await bench.Host.ExecuteCodeAsync("M400");

        Assert.Multiple(async () =>
        {
            Assert.That(reply, Reply.IsEmpty);
            Assert.That(await bench.Host.SettledNumberAsync(model => model.Move.Axes[0].MachinePosition, 100.0, 1e-3),
                        Is.EqualTo(100.0).Within(1e-3), "X went past the limit to 100");
        });
    }
}
