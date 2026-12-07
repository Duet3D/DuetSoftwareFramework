using System;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using DuetAPI.ObjectModel;
using DuetControlServer.Link.Protocol.CanMessages;
using DuetControlServer.Link.Native;
using DuetControlServer.Link.Protocol.Shared;
using Microsoft.Extensions.DependencyInjection;
using NUnit.Framework;

namespace SystemTests.Scenarios.Codes.General;

/// <summary>M957, raising an event</summary>
[TestFixture]
[GCode("M957")]
public class M957Tests : BenchFixture
{
    /// <summary>
    /// M957 raises an event whose macro runs, observed through a global the macro sets.
    /// </summary>
    /// <remarks>
    /// RRF GCodes::RaiseEvent (GCodes3.cpp) queues the event; GCodes::ProcessEvent runs the macro
    /// named by Event::GetMacroFileName, driver-warning.g for driver_warning (Event.cpp,
    /// underscores become dashes). driver_warning's default action only logs, so the raised event
    /// leaves the machine running
    /// </remarks>
    [Test]
    public async Task M957RaisesAnEventAndRunsItsMacro()
    {
        await using Bench bench = await Bench.With("global eventRan = 0\n")
                                             .WithSd(sd => sd.WriteSys("driver-warning.g", "set global.eventRan = global.eventRan + 1\n"))
                                             .StartAsync();

        string reply = await bench.Host.ExecuteCodeAsync("M957 E\"driver_warning\" D0 B1");
        Assert.That(reply, Reply.IsNotError, "M957 accepts a driver_warning event (RRF GCodes::RaiseEvent)");
        await bench.Host.WaitForGlobalAsync("eventRan", 1);
        Assert.That(await bench.Host.GlobalAsync("eventRan"), Is.EqualTo(1),
                    "the raised event ran driver-warning.g once (RRF GCodes::ProcessEvent, Event::GetMacroFileName)");
    }

    /// <summary>
    /// M957 raises controller_disconnect and controller_reconnect, whose macros run, and the link to DuetCANMaster is
    /// left as it was
    /// </summary>
    /// <remarks>
    /// The two events are DSF's own, raised when the link drops and returns (rrf-differences.md section 4). An event
    /// raised by M957 runs its macro and nothing else, as RRF GCodes::RaiseEvent does for its own events
    /// </remarks>
    [TestCase("controller_disconnect", "controller-disconnect.g")]
    [TestCase("controller_reconnect", "controller-reconnect.g")]
    [RrfDifference]
    public async Task M957RaisesALinkEventWithoutTouchingTheLink(string eventName, string macro)
    {
        await using Bench bench = await Bench.With("global eventRan = 0\n")
                                             .WithSd(sd => sd.WriteSys(macro, "set global.eventRan = global.eventRan + 1\n"))
                                             .StartAsync();
        NativeLink link = bench.Host.Services.GetRequiredService<NativeLink>();
        int accepts = bench.CanMaster.Accepts;

        Assert.That(await bench.Host.ExecuteCodeAsync($"M957 E\"{eventName}\" D0 B{Machines.DriverBoard}"), Reply.IsNotError);
        await bench.Host.WaitForGlobalAsync("eventRan", 1);
        Assert.Multiple(async () =>
        {
            Assert.That(link.ResyncCount, Is.Zero, "the link was not resynchronised");
            Assert.That(bench.CanMaster.Accepts, Is.EqualTo(accepts), "nor reconnected");
            Assert.That(await bench.Host.ReadModelAsync(model => model.State.Status), Is.EqualTo(MachineStatus.Idle));
        });
    }

    /// <summary>
    /// controller_disconnect without a macro is logged as an error message, which is its default action, and the link is
    /// left as it was
    /// </summary>
    /// <remarks>rrf-differences.md section 4</remarks>
    [Test]
    [RrfDifference]
    public async Task ControllerDisconnectWithoutAMacroIsLogged()
    {
        await using Bench bench = await Bench.StartAsync();
        int accepts = bench.CanMaster.Accepts;

        Assert.That(await bench.Host.ExecuteCodeAsync($"M957 E\"controller_disconnect\" D0 B{Machines.DriverBoard}"), Reply.IsNotError);
        await bench.Host.WaitForMessageAsync(MessageType.Error, "Lost connection to the controller");
        Assert.Multiple(async () =>
        {
            Assert.That(bench.CanMaster.Accepts, Is.EqualTo(accepts));
            Assert.That(await bench.Host.ReadModelAsync(model => model.State.Status), Is.EqualTo(MachineStatus.Idle));
        });
    }

    /// <summary>M957 without B raises the event on the main board, as RepRapFirmware's does</summary>
    /// <remarks>RRF GCodes::RaiseEvent (GCodes3.cpp) takes CanInterface::GetCanAddress() when B is missing</remarks>
    [Test]
    [Category("KnownGap")]
    public async Task M957WithoutBRaisesTheEventOnTheMainBoard()
    {
        await using Bench bench = await Bench.With("global eventRan = 0\n")
                                             .WithSd(sd => sd.WriteSys("driver-warning.g", "set global.eventRan = param.B + 1\n"))
                                             .StartAsync();

        Assert.That(await bench.Host.ExecuteCodeAsync("M957 E\"driver_warning\" D0"), Reply.IsNotError);
        await bench.Host.WaitForGlobalAsync("eventRan", 1);
    }
}
