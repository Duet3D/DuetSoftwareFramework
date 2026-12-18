using System;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using DuetAPI.ObjectModel;
using DuetControlServer.Link.Protocol.CanMessages;
using DuetControlServer.Link.Protocol.Shared;
using DuetControlServer.Model;
using DuetControlServer.Motion;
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
    /// unused trigger replies "Trigger n (K&lt;action&gt;, &lt;name&gt;) is not configured" (3.7 names the action). RRF
    /// does not report triggers in the object model, so the report is the observable
    /// </remarks>
    [Category("KnownGap")]
    [Test]
    public async Task M581ReportsAnUnconfiguredTrigger()
    {
        await using Bench bench = await Bench.StartAsync();
        string reply = await bench.Host.ExecuteCodeAsync("M581 T2");
        Assert.That(reply, Reply.IsSuccess("Trigger 2 (K2, run macro) is not configured"),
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

    #region Configuring and reporting

    /// <summary>The second and third gpIn inputs of <see cref="Machines.DriverBoard"/>, created as inputs 3 and 4</summary>
    private static readonly string Inputs = $"""
        M950 J3 C"{Expansion.GpioIn(Machines.DriverBoard, 2)}"
        M950 J4 C"{Expansion.GpioIn(Machines.DriverBoard, 3)}"
        """;

    /// <summary>The remote handle under which <see cref="Machines.DriverBoard"/> reports a gpIn input</summary>
    private static RemoteInputHandle InputHandle(int input)
    {
        RemoteInputHandle handle = default;
        handle.Type = (byte)RemoteInputHandle.TypeGpIn;
        handle.Major = (byte)input;
        return handle;
    }

    /// <summary>Report a change of a gpIn input, as its board does</summary>
    private static void SetInput(Bench bench, int input, bool active)
        => bench.CanMaster.InjectInputChange(Machines.DriverBoard, InputHandle(input), active);

    /// <summary>Without K, trigger 0 is an emergency stop, trigger 1 a pause and every other one runs its macro</summary>
    /// <remarks>
    /// RRF truth: TriggerItem::GetAction defaults by number, and the report names the action as "(K&lt;n&gt;, &lt;name&gt;)".
    /// Seen on the emulation bench: M581 T0 is "Trigger 0 (K0, emergency stop) is not configured", M581 T1 is
    /// "Trigger 1 (K1, pause) is not configured" and M581 T31 is "Trigger 31 (K2, run macro) is not configured"
    /// </remarks>
    [TestCase(0, "Trigger 0 (K0, emergency stop) is not configured")]
    [TestCase(1, "Trigger 1 (K1, pause) is not configured")]
    [TestCase(31, "Trigger 31 (K2, run macro) is not configured")]
    [Category("KnownGap")]
    public async Task EachTriggerNumberHasADefaultAction(int trigger, string report)
    {
        await using Bench bench = await Bench.StartAsync();

        Assert.That(await bench.Host.ExecuteCodeAsync($"M581 T{trigger}"), Reply.IsSuccess(report));
    }

    /// <summary>T is required, and must name one of the 32 triggers</summary>
    /// <remarks>
    /// RRF truth: GCodes::ConfigureTrigger reads T with GetLimitedUIValue('T', MaxTriggers), and MaxTriggers is 32 on a
    /// Duet 3. Seen on the emulation bench: M581 is "missing parameter 'T'" and M581 T32 is "parameter 'T' too high"
    /// </remarks>
    [Test]
    [Category("KnownGap")]
    public async Task TIsRequiredAndLimitedTo31()
    {
        await using Bench bench = await Bench.StartAsync();

        Assert.Multiple(async () =>
        {
            Assert.That(await bench.Host.ExecuteCodeAsync("M581"), Reply.IsError(CodeErrors.MissingParameter('T')));
            Assert.That(await bench.Host.ExecuteCodeAsync("M581 T32"), Reply.IsError(CodeErrors.ParameterTooHigh('T')));
            Assert.That(await bench.Host.ExecuteCodeAsync("M581.1 T32 P\"true\""), Reply.IsError(CodeErrors.ParameterTooHigh('T')));
        });
    }

    /// <summary>M581.2 and above are not supported</summary>
    /// <remarks>RRF truth: GCodes::ConfigureTrigger answers warningNotSupported for a fraction above 1. Seen on the emulation bench: M581.2 T2 is the warning "Command is not supported"</remarks>
    [Test]
    public async Task M581Dot2IsNotSupported()
    {
        await using Bench bench = await Bench.StartAsync();

        Assert.That(await bench.Host.ExecuteCodeAsync("M581.2 T2"), Reply.IsWarning(CodeErrors.NotSupported));
    }

    /// <summary>A trigger on an input is reported with its edge and input, and P-1 removes it</summary>
    /// <remarks>
    /// RRF truth: TriggerItem::Configure adds the P inputs to the rising-edge set for S1 (the default) and reports them;
    /// P-1 clears the trigger. Regression: m581-configure-trigger, where after M581 T4 P3 S1 R0 the report is "Trigger 4
    /// fires on a rising edge of endstops/inputs 3", and after M581 T4 P-1 "Trigger 4 is not configured". Seen on the
    /// emulation bench (3.7-dev, which names the action): "Trigger 4 (K2, run macro) fires on a rising edge of
    /// endstops/inputs 3"
    /// </remarks>
    [Test]
    [Category("KnownGap")]
    public async Task AnInputTriggerIsReportedAndPMinus1RemovesIt()
    {
        await using Bench bench = await Bench.StartAsync(Inputs);

        Assert.That(await bench.Host.ExecuteCodeAsync("M581 T4 P3 S1 R0"), Reply.IsEmpty);
        string configured = await bench.Host.ExecuteCodeAsync("M581 T4");
        Assert.That(await bench.Host.ExecuteCodeAsync("M581 T4 P-1"), Reply.IsEmpty);
        string removed = await bench.Host.ExecuteCodeAsync("M581 T4");

        Assert.Multiple(() =>
        {
            Assert.That(configured, Reply.IsSuccess("Trigger 4 (K2, run macro) fires on a rising edge of endstops/inputs 3"));
            Assert.That(removed, Reply.IsSuccess("Trigger 4 (K2, run macro) is not configured"));
        });
    }

    /// <summary>M581.1 P-1 removes an expression trigger</summary>
    /// <remarks>
    /// RRF truth: TriggerItem::Configure takes P-1 with either form. Seen on the emulation bench: after M581.1 T11
    /// P"global.fire" and M581.1 T11 P-1, M581 T11 reports "Trigger 11 (K2, run macro) is not configured"
    /// </remarks>
    [Test]
    [Category("KnownGap")]
    public async Task M581Dot1PMinus1RemovesAnExpressionTrigger()
    {
        await using Bench bench = await Bench.StartAsync("global fire = false");
        await bench.Host.ExecuteCodeAsync("M581.1 T11 P\"global.fire\"");

        Assert.That(await bench.Host.ExecuteCodeAsync("M581.1 T11 P-1"), Reply.IsEmpty);
        Assert.That(await bench.Host.ExecuteCodeAsync("M581 T11"), Reply.IsSuccess("Trigger 11 (K2, run macro) is not configured"));
    }

    /// <summary>S0 watches for a falling edge, S1 for a rising one, the two add up, and S-1 removes the inputs</summary>
    /// <remarks>
    /// RRF truth: TriggerItem::Configure adds P's inputs to the falling-edge set for S0 and the rising-edge set for S1 or
    /// more, and removes them from both for a negative S. Seen on the emulation bench: after M581 T4 P3 S0 the report is
    /// "fires on a falling edge of endstops/inputs 3"; after M581 T4 P3 S1 as well, "fires on a rising edge of
    /// endstops/inputs 3 or a falling edge of endstops/inputs 3"; after M581 T4 P3 S-1, "is not configured". M581 T14 P3
    /// S2 is a rising edge, as S1
    /// </remarks>
    [Test]
    [Category("KnownGap")]
    public async Task SSelectsTheEdgeAndSMinus1RemovesTheInputs()
    {
        await using Bench bench = await Bench.StartAsync(Inputs);

        await bench.Host.ExecuteCodeAsync("M581 T4 P3 S0");
        string falling = await bench.Host.ExecuteCodeAsync("M581 T4");
        await bench.Host.ExecuteCodeAsync("M581 T4 P3 S1");
        string both = await bench.Host.ExecuteCodeAsync("M581 T4");
        await bench.Host.ExecuteCodeAsync("M581 T4 P3 S-1");
        string removed = await bench.Host.ExecuteCodeAsync("M581 T4");
        await bench.Host.ExecuteCodeAsync("M581 T14 P3 S2");
        string s2 = await bench.Host.ExecuteCodeAsync("M581 T14");

        Assert.Multiple(() =>
        {
            Assert.That(falling, Reply.IsSuccess("Trigger 4 (K2, run macro) fires on a falling edge of endstops/inputs 3"));
            Assert.That(both, Reply.IsSuccess("Trigger 4 (K2, run macro) fires on a rising edge of endstops/inputs 3 or a falling edge of endstops/inputs 3"));
            Assert.That(removed, Reply.IsSuccess("Trigger 4 (K2, run macro) is not configured"));
            Assert.That(s2, Reply.IsSuccess("Trigger 14 (K2, run macro) fires on a rising edge of endstops/inputs 3"));
        });
    }

    /// <summary>A trigger can watch several inputs, and axis endstops alongside them</summary>
    /// <remarks>
    /// RRF truth: P takes an array of input numbers, and each axis letter adds that axis's endstop; the report lists the
    /// endstops' letters, then the inputs. Seen on the emulation bench: after M581 T12 P3:4 S0 the report is "fires on a
    /// falling edge of endstops/inputs 3 4"; after M581 T13 P4 X S1, "fires on a rising edge of endstops/inputs X 4".
    /// Regression: m581-trigger-on-axis-endstop, where after M581 T5 X S1 R0 the report is "Trigger 5 fires on a rising
    /// edge of endstops/inputs X"
    /// </remarks>
    [Test]
    [Category("KnownGap")]
    public async Task ATriggerCanWatchSeveralInputsAndEndstops()
    {
        await using Bench bench = await Bench.StartAsync(Machines.Xyz, Inputs);

        await bench.Host.ExecuteCodeAsync("M581 T12 P3:4 S0");
        await bench.Host.ExecuteCodeAsync("M581 T13 P4 X S1");
        await bench.Host.ExecuteCodeAsync("M581 T5 X S1 R0");

        Assert.Multiple(async () =>
        {
            Assert.That(await bench.Host.ExecuteCodeAsync("M581 T12"),
                        Reply.IsSuccess("Trigger 12 (K2, run macro) fires on a falling edge of endstops/inputs 3 4"));
            Assert.That(await bench.Host.ExecuteCodeAsync("M581 T13"),
                        Reply.IsSuccess("Trigger 13 (K2, run macro) fires on a rising edge of endstops/inputs X 4"));
            Assert.That(await bench.Host.ExecuteCodeAsync("M581 T5"),
                        Reply.IsSuccess("Trigger 5 (K2, run macro) fires on a rising edge of endstops/inputs X"));
        });
    }

    /// <summary>R sets when an existing trigger may fire, and the report says so</summary>
    /// <remarks>
    /// RRF truth: R is stored when the trigger watches something, and the report names it. Seen on the emulation bench:
    /// after M581 T5 X Y S1 R1, "fires only when printing on a rising edge of endstops/inputs X Y"; after M581 T5 R2,
    /// "fires only when not printing ..."; after M581 T5 R-1, "if enabled would fire ..."
    /// </remarks>
    [Test]
    [Category("KnownGap")]
    public async Task RSetsWhenTheTriggerMayFire()
    {
        await using Bench bench = await Bench.StartAsync(Machines.Xyz);

        await bench.Host.ExecuteCodeAsync("M581 T5 X Y S1 R1");
        string printing = await bench.Host.ExecuteCodeAsync("M581 T5");
        await bench.Host.ExecuteCodeAsync("M581 T5 R2");
        string notPrinting = await bench.Host.ExecuteCodeAsync("M581 T5");
        await bench.Host.ExecuteCodeAsync("M581 T5 R-1");
        string disabled = await bench.Host.ExecuteCodeAsync("M581 T5");

        Assert.Multiple(() =>
        {
            Assert.That(printing, Reply.IsSuccess("Trigger 5 (K2, run macro) fires only when printing on a rising edge of endstops/inputs X Y"));
            Assert.That(notPrinting, Reply.IsSuccess("Trigger 5 (K2, run macro) fires only when not printing on a rising edge of endstops/inputs X Y"));
            Assert.That(disabled, Reply.IsSuccess("Trigger 5 (K2, run macro) if enabled would fire on a rising edge of endstops/inputs X Y"));
        });
    }

    /// <summary>On a trigger that watches nothing, R or S alone changes nothing and M581 reports instead</summary>
    /// <remarks>
    /// RRF truth: R is only read when the trigger watches something, and S only applies with P or an axis letter, so
    /// neither counts as a change and the report follows. Seen on the emulation bench: M581 T6 R1 and M581 T7 S0 each
    /// answer "Trigger n (K2, run macro) is not configured"
    /// </remarks>
    [TestCase("M581 T6 R1", "Trigger 6 (K2, run macro) is not configured")]
    [TestCase("M581 T7 S0", "Trigger 7 (K2, run macro) is not configured")]
    [TestCase("M581.1 T2", "Trigger 2 (K2, run macro) is not configured")]
    [Category("KnownGap")]
    public async Task OnAnUnusedTriggerROrSAloneReports(string code, string report)
    {
        await using Bench bench = await Bench.StartAsync();

        Assert.That(await bench.Host.ExecuteCodeAsync(code), Reply.IsSuccess(report));
    }

    /// <summary>An expression trigger is reported with its expression, and its condition joins it with "and"</summary>
    /// <remarks>
    /// RRF truth: the report ends "when expression {...} becomes true" for R0, and "and expression {...} becomes true" after
    /// a condition. Regression: m581-1-trigger-on-expression, where after M581.1 T4 P"sensors.gpIn[3].value = 2" R0 the
    /// report is "Trigger 4 fires when expression {sensors.gpIn[3].value = 2} becomes true". Seen on the emulation bench:
    /// after M581.1 T8 P"global.fire" R1, "Trigger 8 (K2, run macro) fires only when printing and expression {global.fire}
    /// becomes true"
    /// </remarks>
    [Test]
    [Category("KnownGap")]
    public async Task AnExpressionTriggerIsReportedWithItsExpression()
    {
        await using Bench bench = await Bench.StartAsync(Inputs, "global fire = false");

        await bench.Host.ExecuteCodeAsync("M581.1 T4 P\"sensors.gpIn[3].value = 2\" R0");
        await bench.Host.ExecuteCodeAsync("M581.1 T8 P\"global.fire\" R1");

        Assert.Multiple(async () =>
        {
            Assert.That(await bench.Host.ExecuteCodeAsync("M581.1 T4"),
                        Reply.IsSuccess("Trigger 4 (K2, run macro) fires when expression {sensors.gpIn[3].value = 2} becomes true"));
            Assert.That(await bench.Host.ExecuteCodeAsync("M581 T8"),
                        Reply.IsSuccess("Trigger 8 (K2, run macro) fires only when printing and expression {global.fire} becomes true"));
        });
    }

    /// <summary>A trigger changes between an expression and inputs or endstops, keeping its condition</summary>
    /// <remarks>
    /// RRF truth: M581 with P or an axis letter deletes the expression, and M581.1 with P clears the inputs and endstops;
    /// R is kept when not given again. Seen on the emulation bench: after M581.1 T8 P"global.fire" R1 then M581 T8 P3, the
    /// report is "fires only when printing on a rising edge of endstops/inputs 3"; after M581 T16 P3 S1 R0 then M581.1 T16
    /// P"global.fire", "fires when expression {global.fire} becomes true", and after M581 T16 X, "fires on a rising edge
    /// of endstops/inputs X"
    /// </remarks>
    [Test]
    [Category("KnownGap")]
    public async Task ATriggerChangesBetweenAnExpressionAndInputs()
    {
        await using Bench bench = await Bench.StartAsync(Machines.Xyz, Inputs, "global fire = false");

        await bench.Host.ExecuteCodeAsync("M581.1 T8 P\"global.fire\" R1");
        await bench.Host.ExecuteCodeAsync("M581 T8 P3");
        string toInputs = await bench.Host.ExecuteCodeAsync("M581 T8");
        await bench.Host.ExecuteCodeAsync("M581 T16 P3 S1 R0");
        await bench.Host.ExecuteCodeAsync("M581.1 T16 P\"global.fire\"");
        string toExpression = await bench.Host.ExecuteCodeAsync("M581 T16");
        await bench.Host.ExecuteCodeAsync("M581 T16 X");
        string toEndstop = await bench.Host.ExecuteCodeAsync("M581 T16");

        Assert.Multiple(() =>
        {
            Assert.That(toInputs, Reply.IsSuccess("Trigger 8 (K2, run macro) fires only when printing on a rising edge of endstops/inputs 3"));
            Assert.That(toExpression, Reply.IsSuccess("Trigger 16 (K2, run macro) fires when expression {global.fire} becomes true"));
            Assert.That(toEndstop, Reply.IsSuccess("Trigger 16 (K2, run macro) fires on a rising edge of endstops/inputs X"));
        });
    }

    /// <summary>An expression that cannot be evaluated is refused, and leaves the trigger unconfigured</summary>
    /// <remarks>
    /// RRF truth: TriggerItem::Configure evaluates the new expression at once, and on an error clears the trigger and
    /// reports the error. Seen on the emulation bench: M581.1 T9 P"nosuch.thing" is "unknown value 'nosuch.thing'" and
    /// M581 T9 then reports "is not configured"; M581.1 T9 P"1 +" is "expected an expression". Only the refusal is checked,
    /// as the wording is the expression parser's
    /// </remarks>
    [TestCase("M581.1 T9 P\"nosuch.thing\"")]
    [TestCase("M581.1 T9 P\"1 +\"")]
    [Category("KnownGap")]
    public async Task AnExpressionThatCannotBeEvaluatedIsRefused(string code)
    {
        await using Bench bench = await Bench.StartAsync();

        string reply = await bench.Host.ExecuteCodeAsync(code);

        Assert.Multiple(async () =>
        {
            Assert.That(reply, Reply.IsError());
            Assert.That(await bench.Host.ExecuteCodeAsync("M581 T9"), Reply.IsSuccess("Trigger 9 (K2, run macro) is not configured"));
        });
    }

    /// <summary>M581.1 takes P only as a string, and M581 only as input numbers</summary>
    /// <remarks>
    /// RRF truth: M581.1 reads P with GetQuotedString, and M581 with GetUnsignedArray. Seen on the emulation bench: M581.1 T10
    /// P3 is "expected a string expression" and M581 T15 P"abc" is "expected number after 'P'", each leaving the trigger
    /// unconfigured. Only the refusal is checked, as the wording is the parser's
    /// </remarks>
    [TestCase("M581.1 T10 P3", 10)]
    [TestCase("M581 T15 P\"abc\"", 15)]
    [Category("KnownGap")]
    public async Task POfTheWrongKindIsRefused(string code, int trigger)
    {
        await using Bench bench = await Bench.StartAsync(Inputs);

        string reply = await bench.Host.ExecuteCodeAsync(code);

        Assert.Multiple(async () =>
        {
            Assert.That(reply, Reply.IsError());
            Assert.That(await bench.Host.ExecuteCodeAsync($"M581 T{trigger}"),
                        Reply.IsSuccess($"Trigger {trigger} (K2, run macro) is not configured"));
        });
    }

    /// <summary>K sets the trigger's action, alone or with P, without a report, and P-1 restores the default</summary>
    /// <remarks>
    /// RRF truth (3.7): K is read with GetLimitedUIValue('K', 5) and stored even on an unused trigger; a code with K does
    /// not report; P-1 resets the action to the trigger number's default. Seen on the emulation bench: M581 T2 K3 answers
    /// nothing and M581 T2 then reports "(K3, feed hold) is not configured"; K4 is "feed hold and abort"; M581 T2 K5 is
    /// "parameter 'K' too high"; after M581 T2 K1 P3 the report is "Trigger 2 (K1, pause) fires on a rising edge of
    /// endstops/inputs 3"; after M581 T2 P-1 it is "Trigger 2 (K2, run macro) is not configured"; M581 T3 K2 answers nothing
    /// </remarks>
    [Test]
    [Category("KnownGap")]
    public async Task KSetsTheActionAndPMinus1RestoresTheDefault()
    {
        await using Bench bench = await Bench.StartAsync(Inputs);

        string k3 = await bench.Host.ExecuteCodeAsync("M581 T2 K3");
        string feedHold = await bench.Host.ExecuteCodeAsync("M581 T2");
        await bench.Host.ExecuteCodeAsync("M581 T2 K4");
        string feedHoldAndAbort = await bench.Host.ExecuteCodeAsync("M581 T2");
        string k5 = await bench.Host.ExecuteCodeAsync("M581 T2 K5");
        await bench.Host.ExecuteCodeAsync("M581 T2 K1 P3");
        string pause = await bench.Host.ExecuteCodeAsync("M581 T2");
        await bench.Host.ExecuteCodeAsync("M581 T2 P-1");
        string reset = await bench.Host.ExecuteCodeAsync("M581 T2");
        string kAlone = await bench.Host.ExecuteCodeAsync("M581 T3 K2");

        Assert.Multiple(() =>
        {
            Assert.That(k3, Reply.IsEmpty, "a code with K does not report");
            Assert.That(feedHold, Reply.IsSuccess("Trigger 2 (K3, feed hold) is not configured"));
            Assert.That(feedHoldAndAbort, Reply.IsSuccess("Trigger 2 (K4, feed hold and abort) is not configured"));
            Assert.That(k5, Reply.IsError(CodeErrors.ParameterTooHigh('K')));
            Assert.That(pause, Reply.IsSuccess("Trigger 2 (K1, pause) fires on a rising edge of endstops/inputs 3"));
            Assert.That(reset, Reply.IsSuccess("Trigger 2 (K2, run macro) is not configured"));
            Assert.That(kAlone, Reply.IsEmpty);
        });
    }

    #endregion

    #region Expression triggers firing

    /// <summary>An expression trigger fires each time its expression goes from false to true, and not while it stays true</summary>
    /// <remarks>
    /// RRF truth: TriggerItem::Check fires when the expression is true and was false at the last evaluation. Seen on the
    /// emulation bench: with M581.1 T2 P"global.fire" R0, setting global.fire true ran trigger2.g once; setting it false
    /// and true again ran it a second time
    /// </remarks>
    [Test]
    [Category("KnownGap")]
    public async Task AnExpressionTriggerFiresOnEachRise()
    {
        await using Bench bench = await Bench.With("global fire = false\nglobal ran = 0\n")
                                             .WithSd(sd => sd.WriteSys("trigger2.g", "set global.ran = global.ran + 1\n"))
                                             .StartAsync();
        await bench.Host.ExecuteCodeAsync("M581.1 T2 P\"global.fire\" R0");

        await bench.Host.ExecuteCodeAsync("set global.fire = true");
        await bench.Host.WaitForGlobalAsync("ran", 1);
        await bench.Host.ExecuteCodeAsync("set global.fire = false");
        await bench.Host.ExecuteCodeAsync("set global.fire = true");
        await bench.Host.WaitForGlobalAsync("ran", 2);

        Assert.That(await bench.Host.GlobalAsync("ran"), Is.EqualTo(2));
    }

    /// <summary>An expression already true when the trigger is configured does not fire it</summary>
    /// <remarks>
    /// RRF truth: TriggerItem::Configure records the expression's value when it is set, so only a later rise fires. Seen
    /// on the emulation bench: M581.1 T3 on an expression that was already true did not run trigger3.g
    /// </remarks>
    [Test]
    [Category("KnownGap")]
    public async Task AnExpressionAlreadyTrueDoesNotFire()
    {
        await using Bench bench = await Bench.With("global fire = true\nglobal ran = 0\n")
                                             .WithSd(sd => sd.WriteSys("trigger3.g", "set global.ran = global.ran + 1\n"))
                                             .StartAsync();

        await bench.Host.ExecuteCodeAsync("M581.1 T3 P\"global.fire\" R0");
        await bench.Host.ExecuteCodeAsync("set global.fire = false");
        await bench.Host.ExecuteCodeAsync("set global.fire = true");
        await bench.Host.WaitForGlobalAsync("ran", 1);
        await Task.Delay(StandstillWaits.Settle);

        Assert.That(await bench.Host.GlobalAsync("ran"), Is.EqualTo(1), "only the rise after configuring fired");
    }

    /// <summary>Triggers that fire together run their macros lowest number first</summary>
    /// <remarks>
    /// RRF truth: GCodes::CheckTriggers runs the lowest pending trigger first. Seen on the emulation bench: with triggers 6
    /// and 5 on the same expression, each appending its number to a global, the global read "56"
    /// </remarks>
    [Test]
    [Category("KnownGap")]
    public async Task TriggersThatFireTogetherRunLowestFirst()
    {
        await using Bench bench = await Bench.With("global fire = false\nglobal order = 0\n")
                                             .WithSd(sd =>
                                             {
                                                 sd.WriteSys("trigger5.g", "set global.order = global.order * 10 + 5\n");
                                                 sd.WriteSys("trigger6.g", "set global.order = global.order * 10 + 6\n");
                                             })
                                             .StartAsync();
        await bench.Host.ExecuteCodeAsync("M581.1 T6 P\"global.fire\" R0");
        await bench.Host.ExecuteCodeAsync("M581.1 T5 P\"global.fire\" R0");

        await bench.Host.ExecuteCodeAsync("set global.fire = true");
        await bench.Host.WaitForModelAsync(model => ModelReads.GlobalValue(model, "order").GetInt32() >= 10, isReady => isReady, "both macros");

        Assert.That(await bench.Host.GlobalAsync("order"), Is.EqualTo(56));
    }

    /// <summary>A trigger that fires while another trigger's macro runs waits for it to finish</summary>
    /// <remarks>
    /// RRF truth: GCodes::CheckTriggers starts a trigger macro only when the trigger input is not already running one
    /// (IsTriggerBusy), keeping the others pending. So trigger 2, fired while trigger 3's macro runs, runs after it even
    /// though its number is lower. The emulation bench cannot fire a trigger during a macro at a chosen time, so this rests
    /// on the source
    /// </remarks>
    [Test]
    [Category("KnownGap")]
    public async Task ATriggerFiredDuringAnotherTriggersMacroWaitsForIt()
    {
        await using Bench bench = await Bench.With("global first = false\nglobal second = false\nglobal order = 0\n")
                                             .WithSd(sd =>
                                             {
                                                 sd.WriteSys("trigger3.g", "set global.second = true\nG4 P500\nset global.order = global.order * 10 + 3\n");
                                                 sd.WriteSys("trigger2.g", "set global.order = global.order * 10 + 2\n");
                                             })
                                             .StartAsync();
        await bench.Host.ExecuteCodeAsync("M581.1 T3 P\"global.first\" R0");
        await bench.Host.ExecuteCodeAsync("M581.1 T2 P\"global.second\" R0");

        await bench.Host.ExecuteCodeAsync("set global.first = true");
        await bench.Host.WaitForModelAsync(model => ModelReads.GlobalValue(model, "order").GetInt32() >= 10, isReady => isReady, "both macros");

        Assert.That(await bench.Host.GlobalAsync("order"), Is.EqualTo(32), "trigger 3's macro finished before trigger 2's started");
    }

    /// <summary>R1 fires only while printing and R2 only while not</summary>
    /// <remarks>
    /// RRF truth: TriggerItem::Check applies the condition with PrintMonitor::IsPrinting. Seen on the emulation bench, not
    /// printing: with R1 the rise of global.fire did not run trigger2.g; with R2 it did
    /// </remarks>
    [Test]
    [Category("KnownGap")]
    public async Task WhenNotPrintingR1DoesNotFireAndR2Does()
    {
        await using Bench bench = await Bench.With("global fire = false\nglobal printingRan = 0\nglobal idleRan = 0\n")
                                             .WithSd(sd =>
                                             {
                                                 sd.WriteSys("trigger2.g", "set global.printingRan = global.printingRan + 1\n");
                                                 sd.WriteSys("trigger3.g", "set global.idleRan = global.idleRan + 1\n");
                                             })
                                             .StartAsync();
        await bench.Host.ExecuteCodeAsync("M581.1 T2 P\"global.fire\" R1");
        await bench.Host.ExecuteCodeAsync("M581.1 T3 P\"global.fire\" R2");

        await bench.Host.ExecuteCodeAsync("set global.fire = true");
        await bench.Host.WaitForGlobalAsync("idleRan", 1);
        await Task.Delay(StandstillWaits.Settle);

        Assert.That(await bench.Host.GlobalAsync("printingRan"), Is.Zero, "the R1 trigger did not fire");
    }

    /// <summary>While a job runs, R1 fires</summary>
    /// <remarks>
    /// RRF truth: TriggerItem::Check lets condition 1 fire while PrintMonitor::IsPrinting. The emulation bench does not run
    /// jobs here, so this rests on the source
    /// </remarks>
    [Test]
    [Category("KnownGap")]
    public async Task WhilePrintingR1Fires()
    {
        using SteppedTimeline timeline = new();
        await using Bench bench = await Bench.With(Machines.Xyz, Machines.Xyz.Homed, "global fire = false\nglobal ran = 0\n")
                                             .SteppedBy(timeline)
                                             .WithSd(sd =>
                                             {
                                                 sd.WriteSys("trigger2.g", "set global.ran = global.ran + 1\n");
                                                 sd.WriteGCode("job.gcode", "G91\nG1 X300 F600\n");
                                             })
                                             .StartAsync();
        await bench.Host.ExecuteCodeAsync("M581.1 T2 P\"global.fire\" R1");
        await timeline.WhileRunningAsync(() => bench.Host.ExecuteCodeAsync("M32 \"0:/gcodes/job.gcode\""));
        await bench.Host.WaitForStatusAsync(MachineStatus.Processing);

        await bench.Host.ExecuteCodeAsync("set global.fire = true");
        await timeline.WhileRunningAsync(() => bench.Host.WaitForGlobalAsync("ran", 1));

        Assert.That(await bench.Host.GlobalAsync("ran"), Is.EqualTo(1));
    }

    /// <summary>An expression that fails to evaluate later disables its trigger, and says so</summary>
    /// <remarks>
    /// RRF truth: TriggerItem::Check sets the condition to -1 when the expression throws, and reports the error with
    /// "Trigger n disabled". Seen on the emulation bench: with M581.1 T7 P"global.arr[global.idx] > 5" R0, setting
    /// global.idx past the end of the array left the report as "Trigger 7 (K2, run macro) if enabled would fire when
    /// expression {global.arr[global.idx] > 5} becomes true"
    /// </remarks>
    [Test]
    [Category("KnownGap")]
    public async Task AnExpressionThatFailsLaterDisablesItsTrigger()
    {
        await using Bench bench = await Bench.StartAsync("global idx = 0\nglobal arr = {1, 2}");
        await bench.Host.ExecuteCodeAsync("M581.1 T7 P\"global.arr[global.idx] > 5\" R0");

        await bench.Host.ExecuteCodeAsync("set global.idx = 5");
        await bench.Host.WaitForMessageAsync(MessageType.Error, "Trigger 7 disabled");

        Assert.That(await bench.Host.ExecuteCodeAsync("M581.1 T7"),
                    Reply.IsSuccess("Trigger 7 (K2, run macro) if enabled would fire when expression {global.arr[global.idx] > 5} becomes true"));
    }

    /// <summary>Trigger 0, and any trigger given K0, is an emergency stop</summary>
    /// <remarks>
    /// RRF truth: GCodes::CheckTriggers carries out an emergencyStop action at once with DoEmergencyStop. Seen on the
    /// emulation bench: M581.1 T0 P"global.fire" R0, and M581.1 T7 K0 P"global.fire" R0, each left state.status "halted"
    /// once global.fire became true
    /// </remarks>
    [TestCase("M581.1 T0 P\"global.fire\" R0")]
    [TestCase("M581.1 T7 K0 P\"global.fire\" R0")]
    [Category("KnownGap")]
    public async Task AnEmergencyStopTriggerHaltsTheMachine(string configure)
    {
        await using Bench bench = await Bench.StartAsync("global fire = false");
        await bench.Host.ExecuteCodeAsync(configure);

        await bench.Host.ExecuteCodeAsync("set global.fire = true");

        await bench.Host.WaitForStatusAsync(MachineStatus.Halted);
    }

    /// <summary>Trigger 0 given K2 runs trigger0.g instead of stopping the machine</summary>
    /// <remarks>
    /// RRF truth: the action decides, not the number. Seen on the emulation bench: with M581.1 T0 K2 P"global.fire" R0,
    /// the rise of global.fire ran trigger0.g and the status stayed idle
    /// </remarks>
    [Test]
    [Category("KnownGap")]
    public async Task Trigger0WithK2RunsItsMacro()
    {
        await using Bench bench = await Bench.With("global fire = false\nglobal ran = 0\n")
                                             .WithSd(sd => sd.WriteSys("trigger0.g", "set global.ran = global.ran + 1\n"))
                                             .StartAsync();
        await bench.Host.ExecuteCodeAsync("M581.1 T0 K2 P\"global.fire\" R0");

        await bench.Host.ExecuteCodeAsync("set global.fire = true");
        await bench.Host.WaitForGlobalAsync("ran", 1);

        Assert.That(await bench.Host.ReadModelAsync(model => model.State.Status), Is.EqualTo(MachineStatus.Idle));
    }

    /// <summary>A pause trigger is ignored when nothing is printing</summary>
    /// <remarks>
    /// RRF truth: GCodes::CheckTriggers drops a pause action when not really printing. Seen on the emulation bench: trigger 1
    /// (pause by default) on an expression that became true left pause.g unrun and the status idle, and so did a trigger
    /// given K1
    /// </remarks>
    [TestCase("M581.1 T1 P\"global.fire\" R0")]
    [TestCase("M581.1 T6 K1 P\"global.fire\" R0")]
    [Category("KnownGap")]
    public async Task APauseTriggerIsIgnoredWhenNotPrinting(string configure)
    {
        await using Bench bench = await Bench.With("global fire = false\nglobal paused = 0\nglobal control = 0\n")
                                             .WithSd(sd =>
                                             {
                                                 sd.WriteSys("pause.g", "set global.paused = global.paused + 1\n");
                                                 sd.WriteSys("trigger9.g", "set global.control = global.control + 1\n");
                                             })
                                             .StartAsync();
        await bench.Host.ExecuteCodeAsync(configure);
        await bench.Host.ExecuteCodeAsync("M581.1 T9 P\"global.fire\" R0");

        await bench.Host.ExecuteCodeAsync("set global.fire = true");
        await bench.Host.WaitForGlobalAsync("control", 1);
        await Task.Delay(StandstillWaits.Settle);

        Assert.Multiple(async () =>
        {
            Assert.That(await bench.Host.GlobalAsync("paused"), Is.Zero, "pause.g did not run");
            Assert.That(await bench.Host.ReadModelAsync(model => model.State.Status), Is.EqualTo(MachineStatus.Idle));
        });
    }

    /// <summary>A pause trigger pauses a running job, and raises an alert saying so</summary>
    /// <remarks>
    /// RRF truth: GCodes::CheckTriggers starts an asynchronous pause for a pause action while printing, which runs pause.g,
    /// and raises the alert "Print paused by external trigger" titled "Printing paused" (RepRap::SendSimpleAlert, a
    /// message box). The emulation bench does not run jobs here, so this rests on the source
    /// </remarks>
    [Test]
    [Category("KnownGap")]
    public async Task APauseTriggerPausesARunningJob()
    {
        using SteppedTimeline timeline = new();
        await using Bench bench = await Bench.With(Machines.Xyz, Machines.Segmented, Machines.Xyz.Homed, "global fire = false\nglobal paused = 0\n")
                                             .SteppedBy(timeline)
                                             .WithSd(sd =>
                                             {
                                                 sd.WriteSys("pause.g", "set global.paused = global.paused + 1\n");
                                                 sd.WriteGCode("job.gcode", "G91\nG1 X300 F600\n");
                                             })
                                             .StartAsync();
        await bench.Host.ExecuteCodeAsync("M581.1 T1 P\"global.fire\" R0");
        await timeline.WhileRunningAsync(() => bench.Host.ExecuteCodeAsync("M32 \"0:/gcodes/job.gcode\""));
        await bench.RunToPositionAsync(timeline, axis: 0, position: 10);

        await bench.Host.ExecuteCodeAsync("set global.fire = true");
        await timeline.WhileRunningAsync(() => bench.Host.WaitForStatusAsync(MachineStatus.Paused));

        Assert.Multiple(async () =>
        {
            Assert.That(await bench.Host.GlobalAsync("paused"), Is.EqualTo(1), "pause.g ran");
            Assert.That(await bench.Host.ReadModelAsync(model => model.State.MessageBox?.Message), Is.EqualTo("Print paused by external trigger"),
                        "the alert RepRap::SendSimpleAlert raises");
            Assert.That(await bench.Host.ReadModelAsync(model => model.State.MessageBox?.Title), Is.EqualTo("Printing paused"));
        });
    }

    /// <summary>A feed-hold-and-abort trigger aborts a running job</summary>
    /// <remarks>
    /// RRF truth (3.7): GCodes::CheckTriggers carries out K4 at once with StopAndAbortMotion, which discards the queued
    /// motion and, while printing, aborts the job (AbortPrint of the file input). The emulation bench does not run jobs
    /// here, so this rests on the source
    /// </remarks>
    [Test]
    [Category("KnownGap")]
    public async Task AFeedHoldAndAbortTriggerAbortsARunningJob()
    {
        using SteppedTimeline timeline = new();
        await using Bench bench = await Bench.With(Machines.Xyz, Machines.Segmented, Machines.Xyz.Homed, "global fire = false")
                                             .SteppedBy(timeline)
                                             .WithSd(sd => sd.WriteGCode("job.gcode", "G91\nG1 X300 F600\nG1 Y50 F600\n"))
                                             .StartAsync();
        await bench.Host.ExecuteCodeAsync("M581.1 T6 K4 P\"global.fire\" R0");
        await timeline.WhileRunningAsync(() => bench.Host.ExecuteCodeAsync("M32 \"0:/gcodes/job.gcode\""));
        await bench.RunToPositionAsync(timeline, axis: 0, position: 10);

        await bench.Host.ExecuteCodeAsync("set global.fire = true");
        await timeline.WhileRunningAsync(() => bench.Host.WaitForModelAsync(model => model.Job.LastFileAborted, true, "job.lastFileAborted"));

        Assert.That(bench.CanMaster.ScheduledSteps(Machines.YDriver), Is.Zero, "the job's Y move never ran");
    }

    #endregion

    #region Input and endstop triggers firing

    /// <summary>An input trigger with S1 fires on the input becoming active, not on it becoming inactive</summary>
    /// <remarks>
    /// RRF truth: TriggerItem::Check fires a rising-edge input when its state changes to active. A second trigger with S0
    /// on the same input shows when the falling edge has been seen. The emulation bench cannot change an input's state, so
    /// this rests on the source
    /// </remarks>
    [Test]
    [Category("KnownGap")]
    public async Task AnInputTriggerFiresOnItsEdge()
    {
        await using Bench bench = await Bench.With(Inputs, "global rising = 0\nglobal falling = 0\n")
                                             .WithSd(sd =>
                                             {
                                                 sd.WriteSys("trigger2.g", "set global.rising = global.rising + 1\n");
                                                 sd.WriteSys("trigger3.g", "set global.falling = global.falling + 1\n");
                                             })
                                             .StartAsync();
        await bench.Host.ExecuteCodeAsync("M581 T2 P3 S1 R0");
        await bench.Host.ExecuteCodeAsync("M581 T3 P3 S0 R0");

        SetInput(bench, 3, active: true);
        await bench.Host.WaitForGlobalAsync("rising", 1);
        SetInput(bench, 3, active: false);
        await bench.Host.WaitForGlobalAsync("falling", 1);

        Assert.Multiple(async () =>
        {
            Assert.That(await bench.Host.GlobalAsync("rising"), Is.EqualTo(1), "the S1 trigger fired on the rise only");
            Assert.That(await bench.Host.GlobalAsync("falling"), Is.EqualTo(1), "the S0 trigger fired on the fall only");
        });
    }

    /// <summary>An input already active when its trigger is configured does not fire it</summary>
    /// <remarks>
    /// RRF truth: TriggerItem::Configure records the inputs' states when the trigger changes, so only a later edge fires.
    /// The emulation bench cannot change an input's state, so this rests on the source
    /// </remarks>
    [Test]
    [Category("KnownGap")]
    public async Task AnInputAlreadyActiveDoesNotFire()
    {
        await using Bench bench = await Bench.With(Inputs, "global ran = 0")
                                             .WithSd(sd => sd.WriteSys("trigger2.g", "set global.ran = global.ran + 1\n"))
                                             .StartAsync();
        SetInput(bench, 3, active: true);
        await bench.Host.WaitForModelAsync(model => model.Sensors.GpIn[3]?.Value, 1, "input 3 active");

        await bench.Host.ExecuteCodeAsync("M581 T2 P3 S1 R0");
        SetInput(bench, 3, active: false);
        SetInput(bench, 3, active: true);
        await bench.Host.WaitForGlobalAsync("ran", 1);
        await Task.Delay(StandstillWaits.Settle);

        Assert.That(await bench.Host.GlobalAsync("ran"), Is.EqualTo(1), "only the edge after configuring fired");
    }

    /// <summary>An endstop trigger fires when the axis's endstop becomes active</summary>
    /// <remarks>
    /// RRF truth: TriggerItem::Check reads EndstopsManager::Stopped for each watched axis and fires on the change. The
    /// emulation bench cannot change an endstop's state, so this rests on the source
    /// </remarks>
    [Test]
    [Category("KnownGap")]
    public async Task AnEndstopTriggerFiresWhenTheEndstopActivates()
    {
        await using Bench bench = await Bench.With(Machines.Xyz, $"M574 X1 S1 P\"{Expansion.GpioIn(Machines.DriverBoard, 0)}\"", "global ran = 0")
                                             .WithSd(sd => sd.WriteSys("trigger5.g", "set global.ran = global.ran + 1\n"))
                                             .StartAsync();
        await bench.Host.ExecuteCodeAsync("M581 T5 X S1 R0");

        bench.CanMaster.InjectInputChange(Machines.DriverBoard, RemoteEndstops.HandleFor(0), active: true);

        await bench.Host.WaitForGlobalAsync("ran", 1);
    }

    #endregion

    #region More on edges, feed holds, simulation and start-up

    /// <summary>S-1 with an axis letter removes that axis's endstop from a trigger</summary>
    /// <remarks>
    /// RRF truth: a negative S clears the named axes from both edge sets. Seen on the emulation bench: after M581 T5 X Y S1
    /// and M581 T5 X S-1 the report is "fires on a rising edge of endstops/inputs Y"; after M581 T5 Y S-1, "is not
    /// configured"
    /// </remarks>
    [Test]
    [Category("KnownGap")]
    public async Task SMinus1RemovesAnEndstop()
    {
        await using Bench bench = await Bench.StartAsync(Machines.Xyz);
        await bench.Host.ExecuteCodeAsync("M581 T5 X Y S1");

        await bench.Host.ExecuteCodeAsync("M581 T5 X S-1");
        string yOnly = await bench.Host.ExecuteCodeAsync("M581 T5");
        await bench.Host.ExecuteCodeAsync("M581 T5 Y S-1");
        string none = await bench.Host.ExecuteCodeAsync("M581 T5");

        Assert.Multiple(() =>
        {
            Assert.That(yOnly, Reply.IsSuccess("Trigger 5 (K2, run macro) fires on a rising edge of endstops/inputs Y"));
            Assert.That(none, Reply.IsSuccess("Trigger 5 (K2, run macro) is not configured"));
        });
    }

    /// <summary>An endstop already active when its trigger is configured does not fire it</summary>
    /// <remarks>
    /// RRF truth: TriggerItem::Configure runs Check to record the watched states when the trigger changes, so only a
    /// later edge fires. The emulation bench cannot change an endstop's state, so this rests on the source
    /// </remarks>
    [Test]
    [Category("KnownGap")]
    public async Task AnEndstopAlreadyActiveDoesNotFire()
    {
        await using Bench bench = await Bench.With(Machines.Xyz, $"M574 X1 S1 P\"{Expansion.GpioIn(Machines.DriverBoard, 0)}\"", "global ran = 0")
                                             .WithSd(sd => sd.WriteSys("trigger5.g", "set global.ran = global.ran + 1\n"))
                                             .StartAsync();
        bench.CanMaster.InjectInputChange(Machines.DriverBoard, RemoteEndstops.HandleFor(0), active: true);
        await bench.Host.WaitForModelAsync(model => model.Sensors.Endstops[0]!.Triggered, true, "the X endstop active");

        await bench.Host.ExecuteCodeAsync("M581 T5 X S1 R0");
        bench.CanMaster.InjectInputChange(Machines.DriverBoard, RemoteEndstops.HandleFor(0), active: false);
        bench.CanMaster.InjectInputChange(Machines.DriverBoard, RemoteEndstops.HandleFor(0), active: true);
        await bench.Host.WaitForGlobalAsync("ran", 1);
        await Task.Delay(StandstillWaits.Settle);

        Assert.That(await bench.Host.GlobalAsync("ran"), Is.EqualTo(1), "only the edge after configuring fired");
    }

    /// <summary>Enabling a disabled trigger takes its input as it is then, so an input that rose while disabled does not fire it</summary>
    /// <remarks>
    /// RRF truth: a disabled trigger is not checked (TriggerItem::Check returns at once for a negative condition), so its
    /// recorded states go stale; giving R again counts as a change, and Configure clears the input states and checks
    /// them afresh without firing. Only a later edge fires. The emulation bench cannot change an input's state, so this
    /// rests on the source
    /// </remarks>
    [Test]
    [Category("KnownGap")]
    public async Task EnablingATriggerTakesItsInputAsItIs()
    {
        await using Bench bench = await Bench.With(Inputs, "global ran = 0")
                                             .WithSd(sd => sd.WriteSys("trigger2.g", "set global.ran = global.ran + 1\n"))
                                             .StartAsync();
        await bench.Host.ExecuteCodeAsync("M581 T2 P3 S1 R-1");
        SetInput(bench, 3, active: true);
        await bench.Host.WaitForModelAsync(model => model.Sensors.GpIn[3]?.Value, 1, "input 3 active");

        await bench.Host.ExecuteCodeAsync("M581 T2 R0");
        SetInput(bench, 3, active: false);
        SetInput(bench, 3, active: true);
        await bench.Host.WaitForGlobalAsync("ran", 1);
        await Task.Delay(StandstillWaits.Settle);

        Assert.That(await bench.Host.GlobalAsync("ran"), Is.EqualTo(1), "the rise while disabled did not fire it on enabling");
    }

    /// <summary>A feed-hold trigger holds the motion, M24 cannot release it while the trigger is still active, and can once it is not</summary>
    /// <remarks>
    /// RRF truth (3.7): GCodes::CheckTriggers carries out K3 with Move::FeedHold, and M24 refuses to release a feed hold
    /// while a feed hold trigger's level is still active (GCodes2.cpp case 24). Seen on the emulation bench: with
    /// M581.1 T6 K3 P"global.fire" R0, after G1 X300 F600 and global.fire set true the status was "held" and X stopped
    /// short; M24 was "Cannot release the feed hold while a feed hold trigger is still active"; after global.fire was set
    /// false, M24 answered nothing and the move went on. The refusal is checked only as an error, the hold by X not
    /// reaching its target
    /// </remarks>
    [Test]
    [Category("LongRunning")]
    [Category("KnownGap")]
    public async Task AFeedHoldTriggerHoldsTheMotionUntilReleased()
    {
        using SteppedTimeline timeline = new();
        await using Bench bench = await Bench.With(Machines.Xyz, Machines.Xyz.Homed, "global fire = false")
                                             .SteppedBy(timeline)
                                             .StartAsync();
        await bench.Host.ExecuteCodeAsync("M581.1 T6 K3 P\"global.fire\" R0");
        await timeline.WhileRunningAsync(() => bench.Host.ExecuteCodeAsync("G90"));
        await bench.Host.ExecuteCodeAsync("G1 X100 F600");
        await bench.RunToPositionAsync(timeline, axis: 0, position: 10);

        await bench.Host.ExecuteCodeAsync("set global.fire = true");
        timeline.Advance(TimeSpan.FromSeconds(12));
        double heldX = await bench.Host.MachinePositionAsync(0);
        string whileActive = await timeline.WhileRunningAsync(() => bench.Host.ExecuteCodeAsync("M24"));
        timeline.Advance(TimeSpan.FromSeconds(2));
        double stillHeldX = await bench.Host.MachinePositionAsync(0);
        await bench.Host.ExecuteCodeAsync("set global.fire = false");
        string released = await timeline.WhileRunningAsync(() => bench.Host.ExecuteCodeAsync("M24"));
        await bench.RunToPositionAsync(timeline, axis: 0, position: 100);

        Assert.Multiple(() =>
        {
            Assert.That(heldX, Is.LessThan(100.0), "the hold stopped X short of its target, long after the move would have ended");
            Assert.That(whileActive, Reply.IsError(), "M24 cannot release the hold while the trigger is active");
            Assert.That(stillHeldX, Is.LessThan(100.0), "and the hold stayed");
            Assert.That(released, Reply.IsEmpty, "once the trigger is inactive, M24 releases the hold");
        });
    }

    /// <summary>A pause trigger is ignored while a feed hold is active</summary>
    /// <remarks>
    /// RRF truth (3.7): GCodes::CheckTriggers drops a pause action when the feed hold is active, as when not printing. A
    /// macro trigger on the same expression shows when the pause trigger has been dealt with. The emulation bench does not
    /// run jobs here, so this rests on the source
    /// </remarks>
    [Test]
    [Category("KnownGap")]
    public async Task APauseTriggerIsIgnoredDuringAFeedHold()
    {
        using SteppedTimeline timeline = new();
        await using Bench bench = await Bench.With(Machines.Xyz, Machines.Segmented, Machines.Xyz.Homed,
                                                   "global hold = false\nglobal pause = false\nglobal paused = 0\nglobal control = 0\n")
                                             .SteppedBy(timeline)
                                             .WithSd(sd =>
                                             {
                                                 sd.WriteSys("pause.g", "set global.paused = global.paused + 1\n");
                                                 sd.WriteSys("trigger9.g", "set global.control = global.control + 1\n");
                                                 sd.WriteGCode("job.gcode", "G91\nG1 X300 F600\n");
                                             })
                                             .StartAsync();
        await bench.Host.ExecuteCodeAsync("M581.1 T6 K3 P\"global.hold\" R0");
        await bench.Host.ExecuteCodeAsync("M581.1 T1 P\"global.pause\" R0");
        await bench.Host.ExecuteCodeAsync("M581.1 T9 P\"global.pause\" R0");
        await timeline.WhileRunningAsync(() => bench.Host.ExecuteCodeAsync("M32 \"0:/gcodes/job.gcode\""));
        await bench.RunToPositionAsync(timeline, axis: 0, position: 10);
        await bench.Host.ExecuteCodeAsync("set global.hold = true");
        timeline.Advance(TimeSpan.FromSeconds(1));

        await bench.Host.ExecuteCodeAsync("set global.pause = true");
        await timeline.WhileRunningAsync(() => bench.Host.WaitForGlobalAsync("control", 1));
        timeline.Advance(TimeSpan.FromSeconds(1));

        Assert.Multiple(async () =>
        {
            Assert.That(await bench.Host.GlobalAsync("paused"), Is.Zero, "pause.g did not run");
            Assert.That(await bench.Host.ReadModelAsync(model => model.State.Status), Is.Not.EqualTo(MachineStatus.Paused));
        });
    }

    /// <summary>During a simulation, feed-hold and feed-hold-and-abort triggers do nothing, and the simulation finishes</summary>
    /// <remarks>
    /// RRF truth (3.7): GCodes::CheckTriggers carries out K3 and K4 only when not simulating. The file itself sets the
    /// global that fires the trigger, part way through. The emulation bench does not run jobs here, so this rests on the
    /// source
    /// </remarks>
    [TestCase(3)]
    [TestCase(4)]
    public async Task DuringASimulationFeedHoldTriggersDoNothing(int action)
    {
        await using Bench bench = await Bench.With(Machines.Xyz, Machines.Xyz.Homed, "global fire = false")
                                             .WithSd(sd => sd.WriteGCode("sim.gcode",
                                                 "G90\nG1 X10 F3000\nset global.fire = true\nG1 X20 F3000\n" + JobDriving.FillerMoves(pairs: 20, feed: 3000)))
                                             .StartAsync();
        await bench.Host.ExecuteCodeAsync($"M581.1 T6 K{action} P\"global.fire\" R0");

        await bench.Host.ExecuteCodeAsync("M37 P\"0:/gcodes/sim.gcode\" F0");
        await bench.Host.WaitForStatusAsync(MachineStatus.Idle, timeoutMs: 60_000);

        Assert.Multiple(async () =>
        {
            Assert.That(await bench.Host.SettledValueAsync(model => model.Job.LastFileSimulated, true), Is.True, "the simulation ran");
            Assert.That(await bench.Host.ReadModelAsync(model => model.Job.LastFileAborted), Is.False, "to its end, not aborted");
        });
    }

    /// <summary>A trigger's macro runs while a job's move is still in progress, without waiting for it</summary>
    /// <remarks>
    /// RRF truth: GCodes::CheckTriggers runs the macro on the trigger input (DoFileMacro on TriggerGCode), apart from the
    /// job's input, so it does not wait for the job's motion. The timeline is held, so the job's move cannot finish. The
    /// emulation bench does not run jobs here, so this rests on the source
    /// </remarks>
    [Test]
    [Category("KnownGap")]
    public async Task ATriggerMacroRunsWithoutWaitingForTheJob()
    {
        using SteppedTimeline timeline = new();
        await using Bench bench = await Bench.With(Machines.Xyz, Machines.Xyz.Homed, "global fire = false\nglobal ran = 0\n")
                                             .SteppedBy(timeline)
                                             .WithSd(sd =>
                                             {
                                                 sd.WriteSys("trigger2.g", "set global.ran = global.ran + 1\n");
                                                 sd.WriteGCode("job.gcode", "G91\nG1 X300 F600\n");
                                             })
                                             .StartAsync();
        await bench.Host.ExecuteCodeAsync("M581.1 T2 P\"global.fire\" R0");
        await timeline.WhileRunningAsync(() => bench.Host.ExecuteCodeAsync("M32 \"0:/gcodes/job.gcode\""));
        await bench.Host.WaitForStatusAsync(MachineStatus.Processing);

        await bench.Host.ExecuteCodeAsync("set global.fire = true");
        await bench.Host.WaitForGlobalAsync("ran", 1);

        Assert.That(await bench.Host.MachinePositionAsync(0), Is.LessThan(300.0), "the job's move was still in progress");
    }

    /// <summary>A trigger that fires while config.g is running runs its macro only after config.g has finished</summary>
    /// <remarks>
    /// RRF truth: config.g runs on the trigger input, and GCodes::CheckTriggers starts a trigger macro only when that
    /// input is idle (TriggerGCode()->GetState() == normal and not IsTriggerBusy), keeping the trigger pending until then.
    /// The macro records whether config.g's last line had run. The emulation bench cannot run config.g's codes as a
    /// session's steps, so this rests on the source
    /// </remarks>
    [Test]
    [Category("KnownGap")]
    public async Task ATriggerFiredDuringConfigRunsAfterIt()
    {
        await using Bench bench = await Bench.With(
                                                 "global fire = false\nglobal configDone = 0\nglobal sawDone = -1\n" +
                                                 "M581.1 T2 P\"global.fire\" R0\nset global.fire = true\nG4 P200\nset global.configDone = 1\n")
                                             .WithSd(sd => sd.WriteSys("trigger2.g", "set global.sawDone = global.configDone\n"))
                                             .StartAsync();

        await bench.Host.WaitForModelAsync(model => ModelReads.GlobalValue(model, "sawDone").GetInt32() >= 0, isReady => isReady, "trigger2.g to run");

        Assert.That(await bench.Host.GlobalAsync("sawDone"), Is.EqualTo(1), "trigger2.g ran after config.g's last line");
    }

    #endregion
}
