using System;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using DuetAPI.ObjectModel;
using DuetControlServer.Link.Protocol.CanMessages;
using DuetControlServer.Link.Protocol.Shared;
using DuetControlServer.Model;
using NUnit.Framework;

namespace SystemTests.Scenarios.Codes.General;

/// <summary>M581 and M581.1, triggers</summary>
[TestFixture]
[GCode("M581", "M581.1")]
public class M581Tests : BenchFixture
{
    /// <summary>
    /// M581 with only a trigger number reports the trigger's configuration.
    /// </summary>
    /// <remarks>
    /// RRF TriggerItem::Configure (TriggerItem.cpp): with nothing to change it reports, and an
    /// unused trigger replies "Trigger n is not configured". RRF does not report triggers in the
    /// object model, so the report is the observable
    /// </remarks>
    [Category("KnownGap")]
    [Test]
    public async Task M581ReportsAnUnconfiguredTrigger()
    {
        await using Bench bench = await Bench.StartAsync();
        string reply = await bench.Host.ExecuteCodeAsync("M581 T2");
        Assert.That(reply, Reply.IsSuccess("Trigger 2 is not configured"),
                    "M581 T2 without parameters reports the trigger (RRF TriggerItem::Configure report branch)");
    }

    /// <summary>
    /// M581.1 configures an expression trigger that runs trigger2.g when the expression becomes
    /// true, observed through a global the macro sets.
    /// </summary>
    /// <remarks>
    /// RRF TriggerItem::Configure command fraction 1 stores the expression and evaluates its
    /// initial value; GCodes::CheckTriggers fires trigger%u.g on the false-to-true transition
    /// (GCodes.cpp). RRF keeps no trigger state in the object model, so the macro's side effect is
    /// the assertion
    /// </remarks>
    [Category("KnownGap")]
    [Test]
    [Category("LongRunning")]
    public async Task M581Dot1ExpressionTriggerRunsItsMacro()
    {
        await using Bench bench = await Bench.With("global fireTrigger = false\nglobal trigRan = 0\n")
                                             .WithSd(sd => sd.WriteSys("trigger2.g", "set global.trigRan = global.trigRan + 1\n"))
                                             .StartAsync();

        string reply = await bench.Host.ExecuteCodeAsync("M581.1 T2 P\"global.fireTrigger\" R0");
        Assert.That(reply, Reply.IsNotError, "M581.1 accepts an expression trigger (RRF TriggerItem::Configure fraction 1)");

        await bench.Host.ExecuteCodeAsync("set global.fireTrigger = true");
        await bench.Host.WaitForGlobalAsync("trigRan", 1, timeoutMs: 5_000);
        Assert.That(await bench.Host.GlobalAsync("trigRan"), Is.EqualTo(1),
                    "the expression's false-to-true transition ran trigger2.g once (RRF GCodes::CheckTriggers)");
    }

    /// <summary>An R that names no condition is refused</summary>
    /// <remarks>
    /// RepRapFirmware stores any R
    /// (<see href="https://github.com/Duet3D/RepRapFirmware/blob/25ec27aec3420b730b2f558aa0564a40247503d2/src/GCodes/TriggerItem.cpp#L220-L226">TriggerItem::Configure</see>).
    /// It takes any negative R as disabling the trigger, which the G-code documentation describes for <c>R-1</c>, and
    /// any other value but 0, 1 or 2 makes a trigger that never fires
    /// (<see href="https://github.com/Duet3D/RepRapFirmware/blob/25ec27aec3420b730b2f558aa0564a40247503d2/src/GCodes/TriggerItem.cpp#L37-L39">TriggerItem::Check</see>,
    /// <see href="https://github.com/Duet3D/RepRapFirmware/blob/25ec27aec3420b730b2f558aa0564a40247503d2/src/GCodes/TriggerItem.cpp#L126-L130">its condition</see>).
    /// DSF takes only the documented <c>R-1</c> as disabling the trigger and refuses an R outside -1 to 2, as it refuses
    /// any other parameter that selects from a set of values (rrf-differences.md section 3.1)
    /// </remarks>
    [TestCase(3)]
    [TestCase(-2)]
    [RrfDifference]
    public async Task M581Dot1RefusesAnRThatNamesNoCondition(int condition)
    {
        await using Bench bench = await Bench.StartAsync("global fireTrigger = false");

        Assert.That(await bench.Host.ExecuteCodeAsync($"M581.1 T2 P\"global.fireTrigger\" R{condition}"),
                    Reply.IsError(CodeErrors.InvalidEnumValue<SbcTriggerService.TriggerCondition>('R')));
    }

    /// <summary>M581.1 R-1 configures a disabled trigger</summary>
    /// <remarks>As in RepRapFirmware, whose G-code documentation gives <c>R-1</c> as disabling the trigger</remarks>
    [Test]
    public async Task M581Dot1TakesRMinus1AsADisabledTrigger()
    {
        await using Bench bench = await Bench.StartAsync("global fireTrigger = false");

        Assert.That(await bench.Host.ExecuteCodeAsync("M581.1 T2 P\"global.fireTrigger\" R-1"), Reply.IsEmpty);
    }

    /// <summary>
    /// A trigger configured with R-1 does not run its macro when its expression becomes true, while a trigger with
    /// R0 on the same expression does
    /// </summary>
    /// <remarks>
    /// As in RepRapFirmware, which skips a trigger whose condition is negative
    /// (<see href="https://github.com/Duet3D/RepRapFirmware/blob/25ec27aec3420b730b2f558aa0564a40247503d2/src/GCodes/TriggerItem.cpp#L37-L39">TriggerItem::Check</see>)
    /// </remarks>
    [Category("KnownGap")]
    [Test]
    [Category("LongRunning")]
    public async Task ADisabledTriggerDoesNotRunItsMacro()
    {
        await using Bench bench = await Bench.With("global fireTrigger = false\nglobal disabledRan = 0\nglobal enabledRan = 0\n")
                                             .WithSd(sd =>
                                             {
                                                 sd.WriteSys("trigger2.g", "set global.disabledRan = global.disabledRan + 1\n");
                                                 sd.WriteSys("trigger3.g", "set global.enabledRan = global.enabledRan + 1\n");
                                             })
                                             .StartAsync();

        await bench.Host.ExecuteCodeAsync("M581.1 T2 P\"global.fireTrigger\" R-1");
        await bench.Host.ExecuteCodeAsync("M581.1 T3 P\"global.fireTrigger\" R0");
        await bench.Host.ExecuteCodeAsync("set global.fireTrigger = true");

        await bench.Host.WaitForGlobalAsync("enabledRan", 1, timeoutMs: 5_000);
        Assert.That(await bench.Host.GlobalAsync("disabledRan"), Is.Zero, "the disabled trigger's macro did not run");
    }
}
