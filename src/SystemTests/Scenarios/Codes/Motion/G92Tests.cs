using System;
using System.Globalization;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using DuetAPI;
using DuetAPI.ObjectModel;
using NUnit.Framework;

namespace SystemTests.Scenarios.Codes.Motion;

/// <summary>G92, setting the position</summary>
[TestFixture]
[GCode("G92")]
public class G92Tests : BenchFixture
{
    /// <summary>
    /// G92 sets the current position without motion: the user position and, with no offsets in
    /// play, the machine position of the named axis take the given value and other axes keep theirs
    /// </summary>
    /// <remarks>RRF GCodes3.cpp SetPositions writes currentUserPosition for the axes mentioned;
    /// Move.cpp reports userPosition and machinePosition</remarks>
    [Test]
    public async Task G92SetsUserAndMachinePosition()
    {
        await using Bench bench = await Bench.StartAsync(Machines.Xye);

        Axis axis0 = await bench.Host.ReadModelAsync(model => model.Move.Axes[0]);
        Axis axis1 = await bench.Host.ReadModelAsync(model => model.Move.Axes[1]);

        await bench.Host.ExecuteCodeAsync("G1 X10 F6000");
        await bench.Host.ExecuteCodeAsync("M400");
        await bench.Host.ExecuteCodeAsync("G92 X50");

        Assert.Multiple(() =>
        {
            Assert.That(axis0.UserPosition, Is.EqualTo(50.0).Within(1e-3),
                        "G92 X50 sets move.axes[0].userPosition (RRF GCodes3.cpp SetPositions)");
            Assert.That(axis1.UserPosition, Is.EqualTo(0.0).Within(1e-3),
                        "G92 X50 leaves move.axes[1].userPosition alone (RRF GCodes3.cpp SetPositions)");
        });
        await bench.WaitForMachinePositionAsync(0, 50.0);
        Assert.That(axis0.MachinePosition, Is.EqualTo(50.0).Within(1e-3),
                    "with no offsets G92 X50 sets move.axes[0].machinePosition too (RRF Move.cpp machinePosition)");
    }

    /// <summary>
    /// G92 E sets the virtual extruder position, which an absolute E is then measured from, and leaves the extruders'
    /// own positions alone
    /// </summary>
    /// <remarks>
    /// RRF GCodes3.cpp SetPositions sets ms.latestVirtualExtruderPosition, reported as move.motionSystems[].virtualEPos
    /// (RawMove.cpp) and the deprecated move.virtualEPos (Move.cpp); LoadExtrusionAndFeedrateFromGCode measures an
    /// absolute E from it
    /// </remarks>
    [Test]
    public async Task G92ESetsTheVirtualExtruderPosition()
    {
        await using Bench bench = await Bench.StartAsync(Machines.Xye, Machines.OneTool, "M82");

        Assert.That(await bench.Host.ExecuteCodeAsync("G92 E5"), Reply.IsEmpty);
#pragma warning disable CS0618
        Assert.That(await bench.Host.ReadModelAsync(model => (model.Move.MotionSystems[0].VirtualEPos, model.Move.VirtualEPos, model.Move.Extruders[0].RawPosition)),
                    Is.EqualTo((5.0f, 5.0f, 0.0f)), "virtualEPos in both places, and the extruder's rawPosition untouched");
#pragma warning restore CS0618

        await bench.Host.ExecuteCodeAsync("G1 E7 F300");
        await bench.Host.ExecuteCodeAsync("M400");
        Assert.Multiple(async () =>
        {
            Assert.That(bench.CanMaster.ScheduledExtrusion(Machines.EDriver), Is.EqualTo(2 * Machines.EStepsPerMm).Within(1e-2f),
                        "G1 E7 extrudes the 2 mm from E5");
            Assert.That(await bench.Host.ReadModelAsync(model => model.Move.MotionSystems[0].VirtualEPos), Is.EqualTo(7.0f));
        });
    }
}
