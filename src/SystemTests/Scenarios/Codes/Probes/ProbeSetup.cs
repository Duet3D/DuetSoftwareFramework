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

namespace SystemTests.Scenarios.Codes.Probes;

/// <summary>X, Y and Z with an endstop and a probe on board 1, and the moves that watch them</summary>
internal static class ProbeSetup
{
    /// <summary>A low-end switch endstop for X on board 1, as M574 configures one</summary>
    internal static readonly string XEndstopLine = $"M574 X1 S1 P\"{Expansion.GpioIn(Machines.DriverBoard, 0)}\"";

    /// <summary>An unfiltered digital Z probe on board 1, as M558 configures one</summary>
    internal static readonly string ProbeLine = $"M558 K0 P8 C\"{Expansion.GpioIn(Machines.DriverBoard, 1)}\"";

    /// <summary>
    /// Start X, Y and Z with a probe triggering at 1.5 mm and <see cref="Compensation.XyzSetup.HeightMapCsv"/> on the
    /// card, and set Z's datum with a G30 the probe triggers
    /// </summary>
    internal static async Task<Bench> StartProbedAsync()
    {
        Bench bench = await Bench.With(Machines.Xyz, $"{ProbeLine} F300\nG31 K0 Z1.5 P500")
                                 .WithSd(sd => sd.WriteSys("heightmap.csv", Compensation.XyzSetup.HeightMapCsv))
                                 .StartAsync();
        try
        {
            await bench.Host.ExecuteCodeAsync("G92 X0 Y0");
            Task<string> probing = bench.Host.ExecuteCodeAsync("G30");
            var dive = await WaitForArmedMoveAsync(bench.CanMaster, 0, "the probing move arriving armed on the probe");
            bench.CanMaster.InjectInputChange(Machines.DriverBoard, RemoteProbes.HandleFor(0), active: true);
            StopMove(bench.CanMaster, dive);
            Assert.That(await probing, Reply.IsEmpty, "G30 sets Z's datum by probing");
            return bench;
        }
        catch
        {
            await bench.DisposeAsync();
            throw;
        }
    }

    /// <summary>Start a bench on X, Y and Z plus per-test configuration lines and SD files</summary>
    internal static Task<Bench> StartBenchAsync(string configExtra = "", Action<VirtualSd>? prepareSd = null)
        => Bench.With(Machines.Xyz, configExtra).WithSd(prepareSd).StartAsync();

    /// <summary>
    /// The scheduled moves that watch an input, in order: a homing or probing move carries the stop
    /// input per driver, so a nonzero handle is what tells them apart from travel moves
    /// </summary>
    internal static (uint MoveId, (byte Board, byte Driver)[] Drivers)[] ArmedMoves(ScriptedCanMaster canMaster)
        => canMaster.SbcPackets(SbcRequest.ScheduleMove)
                    .Select(p => p.DecodeScheduleMove())
                    .Where(m => m.Drivers.Any(d => d.StopOnHandle != 0))
                    .Select(m => (m.Header.MoveId,
                                  m.Drivers.Where(d => d.StopOnHandle != 0)
                                           .Select(d => (d.BoardAddress, d.DriverNumber))
                                           .ToArray()))
                    .ToArray();

    /// <summary>Wait for the (index + 1)th endstop- or probe-armed move to be scheduled</summary>
    internal static async Task<(uint MoveId, (byte Board, byte Driver)[] Drivers)> WaitForArmedMoveAsync(
        ScriptedCanMaster canMaster, int index, string what)
    {
        await canMaster.WaitUntilAsync(() => ArmedMoves(canMaster).Length > index, 20_000, what);
        return ArmedMoves(canMaster)[index];
    }

    /// <summary>Stop an armed move's drivers, as the controller reports a stop it performed</summary>
    internal static void StopMove(ScriptedCanMaster canMaster, (uint MoveId, (byte Board, byte Driver)[] Drivers) move)
        => canMaster.InjectMotionStopped(canMaster.Clock.MasterClock, move.MoveId, move.Drivers);

    /// <summary>One of a probe's axis offsets, or null if the probe has no offset for that axis</summary>
    internal static float? ProbeOffset(Probe probe, int axis)
        => axis < probe.Offsets.Count ? probe.Offsets[axis] : null;

    /// <summary>
    /// Answer every ReadInputsRequest with one reading for the handle it asks about, as a board
    /// answers the read RepRapFirmware's <c>RemoteZProbe::GetCalibratedReading</c> sends a scanning probe
    /// </summary>
    internal static void AnswerReadInputs(ScriptedCanMaster canMaster, int reading)
        => canMaster.OnCanMessage((ushort)CanMessageType.ReadInputsRequest, (fake, header, payload) =>
        {
            CanMessageReadInputsRequest request = CanMessageSerializer.Deserialize<CanMessageReadInputsRequest>(payload);
            CanMessageReadInputsReplyV0 reply = default;
            reply.ResultCode = CodeResult.Ok;
            reply.NumReported = 1;
            reply.Results[0].Handle = request.Pattern;
            reply.Results[0].Reading = reading;
            byte[] whole = new byte[Marshal.SizeOf<CanMessageReadInputsReplyV0>()];
            CanMessageSerializer.Serialize(in reply, whole);
            fake.InjectCanResponse(header.TxToken, (ushort)CanMessageType.ReadInputsReplyV0, header.DstAddress,
                                   whole.AsSpan(0, (int)reply.GetActualDataLength()).ToArray());
        });

    /// <summary>
    /// Trigger a probe where a dive has travelled a given distance, and stop the dive there as the
    /// controller reports a stop it made itself
    /// </summary>
    /// <param name="bench">The bench the dive is running on</param>
    /// <param name="dive">The probing move</param>
    /// <param name="distance">How far along the dive the probe triggers, in the units of its <c>TotalDistance</c> (mm)</param>
    /// <param name="probeNumber">The probe whose input closes</param>
    /// <remarks>
    /// The stop carries the step clock time at which the dive's profile reaches the distance, so the
    /// engine puts the head exactly there whatever the scenario's own timing, and the stopped height
    /// is deterministic. The report waits for that time to pass, as a real trigger cannot be reported
    /// before it happens. The distance must come before the dive decelerates
    /// </remarks>
    internal static async Task TriggerProbeAtAsync(Bench bench, ScheduledMove dive, float distance, int probeNumber = 0)
    {
        uint whenTriggered = dive.WhenReaching(distance);

        await bench.CanMaster.WaitUntilAsync(() => (int)(bench.CanMaster.Clock.MasterClock - whenTriggered) > 0, 20_000,
                                             $"the dive reaching {distance} mm");
        bench.CanMaster.InjectInputChange(Machines.DriverBoard, RemoteProbes.HandleFor(probeNumber), active: true);
        bench.CanMaster.InjectMotionStopped(whenTriggered, dive.MoveId,
                                            dive.Drivers.Select(driver => (driver.BoardAddress, driver.DriverNumber)).ToArray());
    }
}
