using System;
using System.IO;
using System.Threading.Tasks;
using DuetAPI.ObjectModel;
using NUnit.Framework;
using SystemTests.Scenarios.Codes.Probes;
using static SystemTests.Scenarios.Codes.Compensation.XyzSetup;

namespace SystemTests.Scenarios.Codes.Compensation;

/// <summary>M375, loading a height map</summary>
[TestFixture]
[GCode("M375")]
public class M375Tests : BenchFixture
{
    /// <summary>
    /// M375 loads sys/heightmap.csv and enables mesh compensation, exactly as G29 S1 does
    /// </summary>
    /// <remarks>
    /// GCodes2.cpp case 375 calls GCodes::LoadHeightMap in GCodes6.cpp; OM effects as for G29 S1
    /// </remarks>
    [Category("KnownGap")]
    [Test]
    public async Task M375LoadsHeightMap()
    {
        await using Bench bench = await StartXyzAsync(withHeightMap: true);
        DcsTestHost host = bench.Host;

        string loadReply = await host.ExecuteCodeAsync("M375");
        Assert.That(await host.ReadModelAsync(model => model.Move.Compensation.Type), Is.EqualTo(MoveCompensationType.Mesh),
                    "M375 sets move.compensation.type to mesh (RRF Move::GetCompensationTypeString)");
        Assert.That(await host.ReadModelAsync(model => model.Move.Compensation.File), Does.EndWith("heightmap.csv"),
                    "M375 sets move.compensation.file to the loaded map");
        Assert.That(await host.ReadModelAsync(model => model.Move.Compensation.LiveGrid!.Spacings[0]), Is.EqualTo(40).Within(1e-3),
                    "move.compensation.liveGrid.spacings[0] comes from the file's grid");
        Assert.That(loadReply, Reply.IsEmpty, "M375 loads the map silently with no probe configured (RRF GCodes::LoadHeightMap)");
    }

    /// <summary>
    /// M375 with a probe configured warns when Z's datum was not set by probing, and loads the map all the same
    /// </summary>
    /// <remarks>
    /// RRF truth: GCodes::LoadHeightMap returns a warning when <c>zDatumSetByProbing</c> is clear and probe 0 is not
    /// of type none
    /// </remarks>
    [Test]
    public async Task M375WarnsWhenZsDatumWasNotSetByProbing()
    {
        await using Bench bench = await Bench.With(Machines.Xyz, $"{ProbeSetup.ProbeLine}\nG31 K0 Z1.5 P500")
                                             .WithSd(sd => sd.WriteSys("heightmap.csv", HeightMapCsv))
                                             .StartAsync();

        string reply = await bench.Host.ExecuteCodeAsync("M375");

        Assert.Multiple(async () =>
        {
            Assert.That(reply, Reply.IsWarning("Z=0 datum was not determined by probing"));
            Assert.That(await bench.Host.ReadModelAsync(model => model.Move.Compensation.Type), Is.EqualTo(MoveCompensationType.Mesh),
                        "the map is loaded");
        });
    }

    /// <summary>M375 after a G30 has set Z's datum does not warn</summary>
    /// <remarks>RRF truth: probingAtPoint4 sets <c>zDatumSetByProbing</c> with the datum</remarks>
    [Test]
    public async Task M375AfterG30DoesNotWarn()
    {
        await using Bench bench = await ProbeSetup.StartProbedAsync();

        Assert.That(await bench.Host.ExecuteCodeAsync("M375"), Reply.IsSuccess(), "M375 loads the map without a warning");
    }

    /// <summary>Z made not homed loses the datum a probe set, so M375 warns again</summary>
    /// <remarks>RRF truth: <c>SetAxisNotHomed(Z_AXIS)</c>, which M18 Z calls, clears <c>zDatumSetByProbing</c></remarks>
    [Test]
    public async Task M375AfterZIsUnhomedWarnsAgain()
    {
        await using Bench bench = await ProbeSetup.StartProbedAsync();

        await bench.Host.ExecuteCodeAsync("M18 Z");

        Assert.That(await bench.Host.ExecuteCodeAsync("M375"), Reply.IsWarning("Z=0 datum was not determined by probing"));
    }

    /// <summary>
    /// After a move with a height map loaded, Z's machine position is the height the move was given and its step
    /// position carries the map's correction
    /// </summary>
    /// <remarks>
    /// RRF reports move.axes[].machinePosition from the motor positions put back through the kinematics and then
    /// <see href="https://github.com/Duet3D/RepRapFirmware/blob/25ec27aec3420b730b2f558aa0564a40247503d2/src/Movement/Move.cpp#L1557-L1567">Move::InverseAxisAndBedTransform</see>, so with a map
    /// reading <see cref="XyzSetup.HeightMapError"/> everywhere, "G1 Z5" drives Z's motor to 5 mm plus the map and
    /// reports Z at 5
    /// </remarks>
    [Test]
    public async Task TheMachinePositionIsReportedWithoutTheMeshCorrection()
    {
        const float centre = Machines.XyMax / 2;
        await using Bench bench = await StartXyzAsync(withHeightMap: true);
        await bench.Host.ExecuteCodeAsync(FormattableString.Invariant($"G1 X{centre} Y{centre} F6000"));
        Assert.That(await bench.Host.ExecuteCodeAsync("M375"), Reply.IsNotError, "M375 loads the height map");

        await bench.Host.ExecuteCodeAsync("G1 Z5 F600");
        await bench.Host.ExecuteCodeAsync("M400");

        Assert.Multiple(async () =>
        {
            Assert.That(await bench.Host.SettledNumberAsync(model => model.Move.Axes[2].MachinePosition, 5.0), Is.EqualTo(5.0).Within(1e-3),
                        "move.axes[2].machinePosition is the height before the correction");
            Assert.That(await bench.Host.SettledNumberAsync(model => model.Move.Axes[2].StepPos, (5 + HeightMapError) * Machines.ZStepsPerMm),
                        Is.EqualTo((5 + HeightMapError) * Machines.ZStepsPerMm).Within(0.5), "move.axes[2].stepPos includes the map's height");
        });
    }
}
