using System;
using System.Linq;
using System.Threading.Tasks;
using DuetAPI.ObjectModel;
using DuetControlServer.Link.Protocol.CanMessages;
using NUnit.Framework;

namespace SystemTests.Scenarios.Codes.Drivers;

/// <summary>M917, the standstill current percentages</summary>
[TestFixture]
[GCode("M917")]
public class M917Tests : BenchFixture
{
    /// <summary>
    /// M917 sets the standstill current percentage, which is its own setting on the driver rather
    /// than a scaling applied here
    /// </summary>
    /// <remarks>
    /// <c>testcases/drivers/m917-standstill-current-reduction.yaml</c> and
    /// <c>m917-standstill-current-for-extruder.yaml</c>: the percentage itself goes out, in its own
    /// message type, one per drive
    /// </remarks>
    [Test]
    public async Task M917SetsTheStandstillPercentage()
    {
        await using Bench bench = await Bench.StartAsync(DriversRig.Config);

        Assert.That(await bench.Host.ExecuteCodeAsync("M917 X60 Y60 Z60"), Reply.IsEmpty);

        var sent = bench.CanMaster.CanMessages<CanMessageMultipleDrivesRequestStandstillCurrentFactor>();
        Assert.That(sent, Has.Count.EqualTo(3), "one request per axis named");
        Assert.Multiple(() =>
        {
            for (int axis = 0; axis < 3; axis++)
            {
                Assert.That(sent[axis].Message.DriversToUpdate, Is.EqualTo(1 << axis));
                Assert.That(sent[axis].Message.Values[0], Is.EqualTo(60.0f).Within(1e-3),
                            "the percentage itself, not a current");
            }
        });

        Assert.That(bench.CanMaster.CanPayloads<CanMessageMultipleDrivesRequestStandstillCurrentFactor>()
                                   .Select(payload => payload.Payload.Length),
                    Is.All.EqualTo(new CanMessageMultipleDrivesRequestStandstillCurrentFactor { DriversToUpdate = 0b1 }.GetActualDataLength()));

        Assert.That(await bench.Host.ReadModelAsync(model => model.Move.Axes[0].PercentStstCurrent), Is.EqualTo(60),
                    "move.axes[].percentStstCurrent records it");
    }

    /// <summary>M917 on the extruder reaches the board its driver is on</summary>
    /// <remarks><c>testcases/drivers/m917-standstill-current-for-extruder.yaml</c></remarks>
    [Test]
    public async Task M917SetsTheExtruderStandstillPercentage()
    {
        await using Bench bench = await Bench.StartAsync(DriversRig.Config);

        await bench.Host.ExecuteCodeAsync("M917 E50");

        (byte board, CanMessageMultipleDrivesRequestStandstillCurrentFactor sent) =
            bench.CanMaster.LastCanMessage<CanMessageMultipleDrivesRequestStandstillCurrentFactor>();
        Assert.Multiple(() =>
        {
            Assert.That(board, Is.EqualTo(DriversRig.ClosedLoopBoard));
            Assert.That(sent.Values[0], Is.EqualTo(50.0f).Within(1e-3));
        });

        Assert.That(await bench.Host.ExecuteCodeAsync("M917"),
                    Reply.IsSuccess("Motor standstill current % of normal - X:71, Y:71, Z:71, E:50"),
                    "and the report carries every drive (m917-standstill-current-for-extruder.yaml)");
    }

    /// <summary>A negative E value refuses M917, and the extruder's standstill current is left as it was, and no board is told</summary>
    /// <remarks>
    /// RepRapFirmware refuses a negative axis value, but does not check an extruder's
    /// (<see href="https://github.com/Duet3D/RepRapFirmware/blob/25ec27aec3420b730b2f558aa0564a40247503d2/src/GCodes/GCodes2.cpp#L4500-L4525">M917</see>):
    /// it quietly raises <c>E-10</c> to 0%
    /// (<see href="https://github.com/Duet3D/RepRapFirmware/blob/25ec27aec3420b730b2f558aa0564a40247503d2/src/Movement/Move2.cpp#L757-L760">Move::SetMotorCurrent</see>)
    /// and sends that to the extruder's board. DSF refuses a negative extruder value as it does a negative axis
    /// value (rrf-differences.md section 3.1)
    /// </remarks>
    [Test]
    [RrfDifference]
    public async Task M917RefusesANegativeExtruderValue()
    {
        await using Bench bench = await Bench.StartAsync(DriversRig.Config);
        int? before = await bench.Host.ReadModelAsync(model => model.Move.Extruders[0].PercentStstCurrent);

        string reply = await bench.Host.ExecuteCodeAsync("M917 E-10");
        Assert.Multiple(async () =>
        {
            Assert.That(reply, Reply.IsError());
            Assert.That(await bench.Host.ReadModelAsync(model => model.Move.Extruders[0].PercentStstCurrent), Is.EqualTo(before));
            Assert.That(bench.CanMaster.CanMessages<CanMessageMultipleDrivesRequestStandstillCurrentFactor>(), Is.Empty);
        });
    }

    /// <summary>
    /// M917 refused part way keeps the standstill percentage of the axes read before the refusal, and their boards were told
    /// </summary>
    /// <remarks>
    /// As in RRF, whose Move::SetMotorCurrent sends each axis' standstill percentage as GCodes2.cpp case 917 reads it,
    /// so X's board has it before Y is refused. The emulation bench shows it (docs/devel/DECISIONS.md, decision 9)
    /// </remarks>
    [Test]
    public async Task M917RefusedPartWayKeepsAndSendsWhatItApplied()
    {
        await using Bench bench = await Bench.StartAsync(DriversRig.Config);
        int? yBefore = await bench.Host.ReadModelAsync(model => model.Move.Axes[1].PercentStstCurrent);

        string reply = await bench.Host.ExecuteCodeAsync("M917 X40 Y-5");

        Assert.Multiple(async () =>
        {
            Assert.That(reply, Reply.IsError());
            Assert.That(await bench.Host.ReadModelAsync(model => model.Move.Axes[0].PercentStstCurrent), Is.EqualTo(40));
            Assert.That(await bench.Host.ReadModelAsync(model => model.Move.Axes[1].PercentStstCurrent), Is.EqualTo(yBefore), "Y was never applied");
            var sent = bench.CanMaster.CanMessages<CanMessageMultipleDrivesRequestStandstillCurrentFactor>();
            Assert.That(sent.Select(message => (message.Board, message.Message.DriversToUpdate, message.Message.Values[0])),
                        Is.EqualTo(new[] { (DriversRig.MainDriverBoard, (ushort)0b1, 40.0f) }),
                        "X's board is told its standstill percentage");
        });
    }
}
