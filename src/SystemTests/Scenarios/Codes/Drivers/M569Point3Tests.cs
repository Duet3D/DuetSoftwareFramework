using System.Threading.Tasks;
using NUnit.Framework;

namespace SystemTests.Scenarios.Codes.Drivers;

/// <summary>
/// M569.3, reading a motor encoder over the secondary CAN bus
/// </summary>
/// <remarks>
/// It needs ODrives on the second CAN bus and Hangprinter kinematics (RRF CanInterface.cpp ConfigureRemoteDriver case 3), so every other machine takes RepRapFirmware's errorNotSupported path: the drivers are parsed, then the code is declined as an error with nothing sent
/// </remarks>
[TestFixture]
[GCode("M569.3")]
public class M569Point3Tests : BenchFixture
{
    /// <summary>The forms <c>m569-3-read-encoder.yaml</c> sends, on the rig's drivers</summary>
    private static readonly string[] Forms =
    [
        $"M569.3 P{DriversRig.MainDriver(0)}",
        $"M569.3 P{DriversRig.MainDriver(0)} S",
        $"M569.3 P{DriversRig.MainDriver(0)}:{DriversRig.ClosedLoopDriver(0)}",
    ];

    /// <summary>
    /// Every form is declined as an error, not the warning a code nothing knows gets, and nothing reaches the bus
    /// </summary>
    /// <remarks>
    /// On the regression bench, which is not a Hangprinter, RepRapFirmware refuses these forms the same way
    /// (<c>m569-3-read-encoder.yaml</c>). The difference is that RepRapFirmware reads the encoder of an ODrive on
    /// its second CAN bus when the machine is a Hangprinter
    /// (<see href="https://github.com/Duet3D/RepRapFirmware/blob/25ec27aec3420b730b2f558aa0564a40247503d2/src/CAN/CanInterface.cpp#L1162-L1172">CanInterface::ConfigureRemoteDriver</see>),
    /// and DSF has no second CAN bus, so it refuses M569.3 on every machine (rrf-differences.md section 1)
    /// </remarks>
    [TestCaseSource(nameof(Forms))]
    [RrfDifference]
    public async Task M569Point3IsNotSupported(string code)
    {
        await using Bench bench = await Bench.StartAsync(DriversRig.Config);

        string reply = await bench.Host.ExecuteCodeAsync(code);
        Assert.Multiple(() =>
        {
            Assert.That(reply, Reply.IsError(CodeErrors.NotSupported));
            Assert.That(bench.CanMaster.CanMessages(), Is.Empty, "and no board is asked anything");
        });
    }

    /// <summary>M569.3 is declined without waiting for the moves already queued</summary>
    /// <remarks>RRF GCodes3.cpp ConfigureDriver and CanInterface::ConfigureRemoteDriver case 3 take no movement lock</remarks>
    [Test]
    public async Task M569Point3DoesNotWaitForStandstill()
    {
        using SteppedTimeline timeline = new();
        await using Bench bench = await Bench.With(DriversRig.Config).SteppedBy(timeline).StartAsync();

        (bool answered, string reply) = await bench.RunWhileAMoveIsQueuedAsync(timeline, Forms[0]);
        Assert.Multiple(() =>
        {
            Assert.That(answered, Is.True, "M569.3 answers while the X move is held by the frozen timeline");
            Assert.That(reply, Reply.IsError(CodeErrors.NotSupported));
        });
    }

    /// <summary>
    /// M569.3 without P is refused as every M569 sub-code is, before it is declined
    /// </summary>
    /// <remarks><c>error-missing-parameters-drivers-m569.yaml</c> (RRF GCodes3.cpp ConfigureDriver <c>gb.MustSee('P')</c>)</remarks>
    [Test]
    public async Task M569Point3WithoutPIsRefused()
    {
        await using Bench bench = await Bench.StartAsync(DriversRig.Config);

        Assert.That(await bench.Host.ExecuteCodeAsync("M569.3"), Reply.IsError(CodeErrors.MissingParameter('P')));
    }
}
