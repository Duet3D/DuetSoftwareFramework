# Writing system tests

System tests (`src/SystemTests`) run the real DuetControlServer and the real `libduet_realtime_core.so` against a scripted CAN controller (`ScriptedCanMaster`), which records every message DSF sends and answers it as an expansion board would. A scenario sends G-code and asserts on the reply, the object model and the CAN traffic.

This guide covers what to test and how. For how to run the tests and the shared config parts, see [DEVELOPER.md](../../DEVELOPER.md#run-the-tests). The conventions are also summarised in [AGENTS.md](../../AGENTS.md#tests).

## Where scenarios go

- A code's scenarios go in `Scenarios/Codes/<Subsystem>/<Code>Tests.cs`, one fixture per code or per family of codes documented together (`M140M141Tests`), tagged `[GCode("M140", "M141")]`. The subsystem folders follow the handler partials in `src/DuetControlServer/Codes/Handlers`.
- Behaviour that does not belong to one code (job control, the move path, the link) goes in `Scenarios/Behaviour/<Area>`.
- Every fixture derives from `BenchFixture`, which prints the DuetControlServer log when a test fails.

```bash
scripts/test.py system --code M350                               # every scenario tagged with a code
scripts/test.py system --filter 'FullyQualifiedName~M350Tests'   # one fixture
```

Always run tests through `scripts/test.py`, never `dotnet test`, and filter to the fixtures you changed: the full suite takes many minutes.

## Anatomy of a scenario

```csharp
/// <summary>One request goes to each board, carrying every driver named on it</summary>
/// <remarks>RRF Move.cpp UpdateRemoteStepsPerMmAndMicrostepping; testcases/drivers/m350-microstepping-for-extruder.yaml</remarks>
[Test]
public async Task M350SendsOneRequestPerBoard()
{
    await using Bench bench = await Bench.StartAsync(DriversRig.Config);                         // 1. only what the scenario needs

    Assert.That(await bench.Host.ExecuteCodeAsync("M350 X32 E64 I1"), Reply.IsEmpty);           // 2. the reply

    var sent = bench.CanMaster.CanMessages<CanMessageMultipleDrivesRequestStepsPerUnitAndMicrostepping>();
    Assert.That(sent.Select(s => s.Board),                                                      // 3. the outgoing CAN
                Is.EquivalentTo(new[] { DriversRig.MainDriverBoard, DriversRig.ClosedLoopBoard }));

    Assert.That(await bench.Host.ReadModelAsync(m => m.Move.Axes[0].Microstepping.Value),     // 4. the object model
                Is.EqualTo(32));
}
```

1. **Start the bench with only what the scenario uses.** `Bench.StartAsync()` enables CAN and configures nothing else. Add parts from `src/SystemTests/Host/Config` (`Machines.Xye`, `DriversRig.Config`, `JobMacros.Instrumented`, ...) or your own lines. Use `Bench.With(...).WithController(...).WithSd(...)` to script boards or files before the bench starts. The capture is cleared once `config.g` has run, so don't call `ClearCapture()` after starting. Use `KeepingConfigTraffic()` if you need the start-up traffic.
2. **Check the reply with `Reply`**: `Reply.IsEmpty`, `Reply.IsSuccess(text)`, `Reply.IsWarning(text)`, `Reply.IsError(text)` or `Reply.IsNotError`. Each checks the severity and that the reply contains the text. Never use `Is.EqualTo`, `Does.Contain` or trimming. Take the wording of the refusals every code shares from `CodeErrors` (`MissingParameter`, `ParameterTooHigh`, `InvalidEnumValue<T>`, `NotSupported`, `CanResponseTimeout`, ...).
3. **Check the outgoing CAN messages field by field** with `CanMessages<T>()`, `LastCanMessage<T>()` or `CanPayloads<T>()` (when the payload length matters). A code that must send nothing is checked with `Assert.That(bench.CanMaster.CanMessages(), Is.Empty)`.
4. **Check every object model change** with `bench.Host.ReadModelAsync(...)` and the helpers in `ModelReads`. That includes every setting the code sends to a board, since DSF reconfigures a board that reconnects from the object model alone.

Interpolate boards, drivers, ports and the values you assert into the config strings, so that the config and the assertions cannot drift apart: `Expansion.Driver(Machines.DriverBoard, Machines.XDriver)`, `Expansion.Out(Machines.DriverBoard, 3)`, `DriversRig.MainDriver(0)`, `Machines.XyStepsPerMm`. A `[TestCase]` argument cannot be interpolated, so cases that name a driver or port go in a `[TestCaseSource]` array.

The `<summary>` says the behaviour in one sentence. The `<remarks>` cite where that behaviour comes from: the RRF function, the regression case, the wiki.

### Scripting the expansion boards

By default the controller acknowledges every request with an empty success reply. Script anything else:

| To test | Use |
| --- | --- |
| A board's report or warning | `WithController(c => c.ReportWith<CanMessageM569>(text, CodeResult.Warning))` |
| An answer that depends on the request | `c.AnswerWith<T>(message => (result, text))`, or `c.OnCanMessage(type, handler)` with `InjectStandardReply` |
| A board that never answers | `c.NeverAnswer<T>()`, expecting `CodeErrors.CanResponseTimeout(board)` |
| A board missing from the bus | `bench.CanMaster.ScriptCanSendStatus(CanStatus.ResponseTimeout)` |
| Unsolicited messages from a board | `InjectHeatersStatus`, `InjectFansReport`, `InjectSensorReport`, `InjectInputChange`, `InjectAnnounce`, `InjectBoardStatus`, `InjectMotionStopped`, ... |

### What a code's scenarios should cover

- Every parameter and every edge case of its input: missing, too low or too high, the wrong array length, an invalid enum value, an unknown board, driver or port.
- Every object model field the code changes, including any field added so the machine can be reconfigured from the model (see [below](#the-object-model-has-to-be-able-to-reconfigure-the-machine)).
- Every message the code sends, field by field, and the board each one goes to.
- Every response a board can send back: success, a report, a warning, an error and no answer at all.
- A parameter that selects a mode, type or action is read with `GetEnum`/`TryGetEnum`. Its scenarios write the values as numbers in the G-code (not the enum), compare model fields with the enum's members, and expect `CodeErrors.InvalidEnumValue<T>` for a value outside the set.

### Categories

- `[Category("KnownGap")]` marks a scenario that asserts behaviour DSF does not have yet. These are excluded by default, and the category comes off when the source is fixed. `--tag-known-gaps` rewrites the categories to match a run.
- `[Category("LongRunning")]` marks the slowest scenarios; `--skip-long-running` leaves them out.

## Migrating RRF functionality

When porting a code from RepRapFirmware, the scenarios capture RRF's behaviour, so the scenarios pin the port, not the implementation. Write them before the implementation where you can. If you are asked only for tests, write the scenarios and tag the failing ones `KnownGap` rather than changing DuetControlServer. The exception is the object model: a scenario may need fields that don't exist yet (see [below](#the-object-model-has-to-be-able-to-reconfigure-the-machine)).

### 1. Find out what RRF does

Check every reference that is available:

- **The RRF source** in `src/RepRapFirmware/src` (read-only). Grep the call sites before concluding DSF differs.
- **The regression suite references** for the cases that cover the code: real RRF hardware, recorded reply, CAN frames and object model change. See [AGENTS.md](../../AGENTS.md#regression-suite-real-hardware) for the API. Check `known_bad` before trusting a reference. The regression server may not be available.
- **The G-code documentation** in the [Duet wiki source](https://github.com/Duet3D/wiki-content).

If they disagree, one of them probably has a bug. Report it rather than choosing one silently. Where the G-code documentation seems to disagree with RRF, or is unclear, confirm what RRF does on the emulation bench (step 2) before reporting it, then record it in [WIKI_INACCURACIES.md](WIKI_INACCURACIES.md).

### 2. Observe RRF on the emulation bench

The emulation bench runs the real RRF and DSF firmware images in Renode. For a scenario it records every reply, CAN frame (decoded), object model change and pin change, on both stacks, and compares them. It is the quickest way to see exactly what RRF sends for an input the regression suite doesn't cover, and what DSF does differently. Details are in [src/DuetEmulation/README.md](../../src/DuetEmulation/README.md).

Explore a step at a time:

```bash
scripts/emulate.py serve &                                     # page at http://127.0.0.1:8770/
scripts/emulate.py start --board 1=EXP3HC --config 'M584 X1.0' --config 'M92 X80'
scripts/emulate.py send 'M350 X32 I1'                          # reply on each stack
scripts/emulate.py capture --text                              # the CAN frames and object model changes
scripts/emulate.py differences                                 # where DSF and RRF differ
scripts/emulate.py om move.axes                                # the object model at a key, on each stack
```

Or write a scenario file and run it on both stacks:

```bash
scripts/emulate.py run my-case.yaml                            # captures in build/emulation/scenarios/<name>/
```

Use what you observe to write the assertions, not as the assertions themselves. The comparison flags every difference, and some differences are acceptable (see below). The bench doesn't model everything either; the [emulation README](../../src/DuetEmulation/README.md) lists what is missing.

### 3. Decide what has to match

**DSF must match RRF in:**

| What | How to assert it |
| --- | --- |
| Object model changes | Every field the code changes, read back with `ReadModelAsync`, with RRF's values |
| Outgoing CAN messages | The message type, destination board and every field, as RRF sends them (except as noted below) |
| Incoming CAN messages from expansion boards | Script each reply and unsolicited message a board can send, and assert what DSF does with it: the reply, the model and any follow-up messages |
| G-code results | The severity, and the content of reports (the values a report gives), except as noted below |
| The success path | The sequence of what happens for valid input: which messages go out, what the model ends up as, and what the code replies |

#### The object model has to be able to reconfigure the machine

DSF must be able to reconfigure any expansion board that reconnects from the object model alone, so every setting a configuration code sends to a board must be recorded in the model. RRF keeps many of these settings in private fields that its object model doesn't show. When that happens, add the field or model class to `src/DuetAPI/ObjectModel`, and assert it in the scenario like any other model change. The field follows DSF's model conventions, not anything RRF does. Transient state, such as whether a driver is enabled or the current position, is exempt. A field that RRF lacks will show up as a difference on the emulation bench; that difference is expected.

**DSF need not match RRF in:**

| What | Why, and what to assert instead |
| --- | --- |
| The state RRF leaves on the error path | RRF often applies part of a code before refusing the rest, leaving the machine in an undefined state. DSF must leave the object model and the boards consistent with each other, usually unchanged. Assert that, not RRF's half-applied state. |
| The wording of replies | DSF standardises and improves the wording of many error messages. Assert the severity and the key text with `Reply.IsError(...)`, using `CodeErrors` for shared refusals. |
| The order of some CAN messages, or how they are split | Where a code addresses several boards (such as `M350`), the order between boards doesn't matter, and several messages can be combined into one. Assert what each board receives, with `Is.EquivalentTo` or per board, not the sequence. Use the emulation bench to confirm each board ends up configured the same where possible. |
| Some severities | Where RRF is inconsistent (such as one unsupported code returning an error while the rest return a warning), DSF follows the convention, not the outlier. Assert DSF's severity. A code with no handler is a warning, as RRF's `warningNotSupported` is: `Reply.IsWarning(CodeErrors.NotSupported)`. A form that a handler or a board declines is an error, as in RRF: `Reply.IsError(CodeErrors.NotSupported)`. |

Every deliberate difference that will remain once the migration is complete goes in [rrf-differences.md](../../src/Documentation/articles/rrf-differences.md), as a short bullet that links to the scenario asserting it, as [AGENTS.md](../../AGENTS.md#documentation-conventions) describes. Mark the scenario `[RrfDifference]` and note the difference in its `<remarks>` too, so a reader comparing the scenario with RRF knows it is intended; `tests/scripts/test_rrf_differences.py` checks that the article's links and the marked tests are the same, as [AGENTS.md](../../AGENTS.md#tests) describes. A difference that doesn't fall under the list above needs approval before you write a scenario for it.

### 4. Write the scenarios, then the code

1. Write the scenarios from what RRF does. Cite the RRF function and the regression case in each `<remarks>`.
2. Run them. Tag the ones that fail because DSF doesn't implement the behaviour yet as `KnownGap`.
3. Implement the port, and take `KnownGap` off as each scenario passes.
4. If the regression suite found the deviation, the scenario that reproduces it comes first, before the fix.
