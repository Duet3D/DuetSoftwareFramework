# Decisions

Decisions the maintainer has made, numbered in the order they were made. Each records the context, the options as a lettered list, the decision by its letter, and how difficult it is to implement and how fragile the result is. Questions still waiting for an answer are in [QUESTIONS.md](QUESTIONS.md); how they get here is in [AGENT_WORKFLOW.md](AGENT_WORKFLOW.md#questions-to-the-maintainer).

## 1. RRF references that record `move.motionSystems[].userPosition` are marked known-bad

[RepRapFirmware#1352](https://github.com/Duet3D/RepRapFirmware/issues/1352): RRF reports `move.motionSystems[].userPosition` from `raw.coords`, the head position in machine coordinates, where it should match `move.axes[].userPosition`. The regression references `g53-machine-coordinates`, `g68-rotate-coordinates` and `g29-probe-on-mapped-tool-carriage` record RRF's value, which DSF is to correct (`G92Tests.TheMotionSystemUserPositionIsTheAxesUserPosition`).

Options:

- **(a)** Mark the cases `known_bad` now.
- **(b)** Mark them once DSF reports the field.
- **(c)** Leave them until RRF's fix is re-recorded.

Decision: (a), they are marked `known_bad` with `kind: bug` and a link to #1352 now. A small edit to three cases, not fragile, but to be undone when RRF's fix is re-recorded.

## 2. `G92` keeps ignoring the workplace offset, as RRF does

[RepRapFirmware#1353](https://github.com/Duet3D/RepRapFirmware/issues/1353): RRF's `G92` ignores the workplace offset, unlike the wiki and NIST RS274NGC (after `G10 L2 P1 X20`, `G92 X50` makes the machine position 50 and the user position 30).

Options:

- **(a)** Keep RRF's behaviour until the issue is answered.
- **(b)** Change the scenarios now to expect the workplace offset to be applied, as a KnownGap.

Decision: (a), DSF keeps RRF's behaviour. `G92Tests.G92IgnoresTheWorkplaceOrigin` pins it and links the issue, and `WIKI_INACCURACIES.md` keeps its entry. Following RRF's fix later is a small change to DSF's `G92` handler and one scenario; the fragile part is the exception that system macros need to keep setting the machine position.

## 3. `G92` in a system macro

With `G92` applying the workplace offset, homing files that use it to set the machine position would need an exception.

Options:

- **(a)** `G92` sets machine coordinates in a system macro.
- **(b)** As (a), and also after `G53`.
- **(c)** No exception: `G92` applies the workplace offset everywhere.
- **(d)** Decide when RRF answers #1353.

Decision: (d), as no exception is needed while `G92` keeps RRF's behaviour (decision 2).

## 4. A board that refuses a new port for an existing `M308` sensor deletes the sensor

`M308 S<n> P"<b>.<newport>"` on a sensor that already exists asks its board to move the sensor to the new port. Duet3Expansion's `IoPort::Allocate` (`src/Duet3Expansion/src/Hardware/IoPorts.cpp`) releases the old port before it looks up the new one, so when it refuses the new port the board's sensor is left with no port, while `sensors.analog[n].port` still names the old one.

Options:

- **(a)** Keep it as it is: the model keeps the old port and the board has none.
- **(b)** Fix `IoPort::Allocate` to claim the new port before it releases the old one, so a refusal leaves the board's sensor on its old port.
- **(c)** On a refusal, DSF sends the sensor's old configuration back to the board.
- **(d)** On a refusal, DSF deletes the sensor on the board and in the model.

Decision: (d). After the board's refusal DSF sends the board `M308 S<n> P"nil"` and removes `sensors.analog[n]`, as it does for a sensor whose creation is refused; `M308Tests.M308DeletesTheSensorWhenItsBoardRefusesANewPort` pins it. A small change to the M308 amendment path in DSF, reusing the release a refused creation already sends, and not fragile; a user who mistypes the port has to configure the sensor again.

## 6. `M574 P"nil"` removes the endstop

RRF's `SwitchEndstop::Configure` hands each port name to `IoPort::AssignPort`, which takes `nil` as no pin, so `M574 X1 S1 P"nil"` creates a switch endstop with one port that never triggers. Everywhere else in RRF and DSF, `nil` deletes (`M950 C"nil"`, `M308 P"nil"`), and the wiki documents only `M574 X0` for deleting an endstop. DSF refused `nil` as a port on board 0.

Options:

- **(a)** Follow RRF: `P"nil"` makes a switch endstop with no pin that never triggers.
- **(b)** Keep DSF's refusal, as a port that does not name an expansion board.
- **(c)** Treat `P"nil"` as `M574 X0`: delete the axis' endstop and free its pins.

Decision: (c), following the convention rather than the one code that differs. `P"nil"` and `P"<board>.nil"` take the position 0 path in the `M574` handler, recorded in `rrf-differences.md` and pinned by `M574Tests.NilPortRemovesTheEndstop`. A small change, and not fragile.

## 9. Driver codes refused part way in rrf-differences.md

rrf-differences.md section 6.1 said "`M92`, `M350` and `M584` refused part way send the boards what they applied before the refusal. RepRapFirmware keeps it in its own settings and tells no board." For `M584`, RepRapFirmware also sends what it applied: `DoDriveMapping` records a refused `P` and still sends the steps per mm of every drive it mapped. `M906` sends each drive as it reads it, so it matches too. `M913` and `M917` had not been checked.

Options:

- **(a)** Drop `M584` from the bullet, leaving `M92` and `M350`.
- **(b)** Keep the bullet as it is.
- **(c)** Drop `M584`, and add `M913` and `M917` if the emulation bench shows RepRapFirmware tells no board for them.

Decision: (c). The emulation bench shows RepRapFirmware sending X's new value for `M913`, `M917` and `M906` before refusing Y, as `Move::SetMotorCurrent` sends each axis as it is read, and sending nothing for `M92` and `M350`. So the bullet names `M92` and `M350` only, and `M913Tests.M913RefusedPartWayKeepsAndSendsWhatItApplied` and `M917Tests.M917RefusedPartWayKeepsAndSendsWhatItApplied` pin the matching behaviour. A documentation change and two scenarios, not fragile. `scripts/emulate.py run driver-codes-refused-part-way.yaml --stack rrf`:

```yaml
name: driver codes refused part way
stacks: [rrf]
boards:
  1: EXP3HC
config: |
  M584 X1.0 Y1.1
  M92 X80 Y80
  M906 X400 Y400
steps:
  - code: M913 X50 Y-5
  - code: echo move.axes[0].percentCurrent
  - code: M917 X40 Y-5
  - code: echo move.axes[0].percentStstCurrent
  - code: M906 X600 Y-5
  - code: echo move.axes[0].current
  - code: M92 X200 Y0
  - code: echo move.axes[0].stepsPerMm
  - code: M350 X32 Y-1
  - code: echo move.axes[0].microstepping.value
```

```text
2.980000 > M913 X50 Y-5
2.980000 CAN 0->1 SetMotorCurrents {"DriversToUpdate":1,"Values":[200],"RequestId":4,"Zero":0}
3.020000 < error: at column 11: M913: value must be not less than zero
3.220000 > M917 X40 Y-5
3.220000 CAN 0->1 SetStandstillCurrentFactor {"DriversToUpdate":1,"Values":[40],"RequestId":5,"Zero":0}
3.260000 < error: at column 11: M917: value must be not less than zero
3.460000 > M906 X600 Y-5
3.460000 CAN 0->1 SetMotorCurrents {"DriversToUpdate":1,"Values":[300],"RequestId":6,"Zero":0}
3.500000 < error: at column 12: M906: value must be not less than zero
3.700000 > M92 X200 Y0
3.740000 < error: at column 11: M92: value must be greater than zero
3.840000 > echo move.axes[0].stepsPerMm
3.880000 < 200.00
3.960000 > M350 X32 Y-1
4.000000 < error: at column 11: M350: expected number after 'Y'
4.100000 > echo move.axes[0].microstepping.value
4.140000 < 32
```

## 10. "A collection of objects, such as `move.axes`, has no value"

rrf-differences.md section 6.3 said a collection of objects has no value while a collection of scalars has. DSF evaluates `move.axes` to an array of `{object}` stand-ins (`LocalExpressionEvaluation.ObjectResolvesAsAStandIn`), and `echo move.axes` prints `[{object},{object},{object}]`, as RepRapFirmware's `ExpressionValue::AppendAsString` does. The only remaining difference, that such a value cannot be stored in a variable, is the bullet before it.

Options:

- **(a)** Remove the bullet.
- **(b)** Keep the bullet and change DSF back to refusing a collection of objects in an expression.

Decision: (a), the bullet is removed. A one-line documentation change, not fragile.

## 11. "An expression that cannot be evaluated is an error, not null"

rrf-differences.md section 6.3 listed this as a difference, but RepRapFirmware also throws for an expression it cannot evaluate (`unknown value '<path>'`). Only the wording differs, which the bullet on reply wording covers.

Options:

- **(a)** Remove the bullet.
- **(b)** Keep it.

Decision: (a), the bullet is removed. A one-line documentation change, not fragile.

## 12. Input shaping in rrf-differences.md

rrf-differences.md section 7 said the expansion boards shape the moves, so the reported position leads the real one while accelerating. RepRapFirmware also has expansion boards shape the moves of their own drivers (`AxisShaper::UpdateRemoteInputShaping`), so its reported position leads in the same way for every driver on a CAN board. The difference follows from DSF having no drivers on the main board (section 1).

Options:

- **(a)** Remove the section.
- **(b)** Keep it, reworded to say the reported position is unshaped for every driver, as it is in RepRapFirmware for drivers on expansion boards.
- **(c)** Keep it as it is.

Decision: (a), the section is removed and the pause section after it is now section 7, with the references to it corrected. A documentation change, not fragile.

## 13. "Segments already sent to the boards are not recalled"

rrf-differences.md listed this as a difference of the pause, but RepRapFirmware cannot recall a move it has committed either; it limits how soon the pause in the bullet before it can stop.

Options:

- **(a)** Fold it into the bullet before it.
- **(b)** Keep it as its own bullet.

Decision: (a), the pause bullet says it stops "at the earliest segment boundary it can, after the segments already sent to the boards", and keeps both bullets' links. A documentation change, not fragile.

## 14. Asking a switch's board for its state before a homing move

rrf-differences.md section 2.3 said `M119` and homing use the state the boards report as it changes, and that no board is asked before a homing move; endstops.md called that deliberate. But endstops.md §13 lists as a known limit that RepRapFirmware's `SwitchEndstop::PrimeAxis` re-enables each remote handle and re-reads its state every move, which is how it notices a board that reset and lost its monitors.

Options:

- **(a)** Keep the difference: nothing is asked before a homing move, and a board that resets has its monitors re-created when it announces itself.
- **(b)** Port `PrimeAxis` for switches: ask each remote switch's board to watch it and read its state before every homing move, remove the bullet, and change the scenarios.

Decision: (b), ported on its own feature branch. On this one the bullet is removed, endstops.md no longer calls it deliberate, and `ScheduleMoveEndstopTests.EachSwitchsBoardIsAskedForItsStateBeforeAHomingMove` and `ABoardRefusingToWatchItsSwitchFailsTheHomingMove` pin RepRapFirmware's behaviour as known gaps (KNOWN_BUGS.md, Endstops, with the emulation bench capture). RepRapFirmware's `M119` asks no board either (`SwitchEndstop::Stopped` reads the state the board last reported), so `M119Tests.M119AsksNoBoard` stays and says it matches. A moderate change to `SwitchEndstopKind`, which gets a `PrepareAsync`, adding a round trip per switch's board to every homing move; fragile only if a board is slow to answer, which the CAN request timeout bounds.

## 15. The severity of a code DSF does not support

`WRITING_SYSTEM_TESTS.md` said a scenario asserts `Reply.IsError(CodeErrors.NotSupported)` for an unsupported code. A code with no handler, such as `M914`, `M954`, `M576` and `M670`, replies with a warning, as RepRapFirmware's `warningNotSupported` does, while a form a handler or a board declines, such as `M569.3` and `M569.8`, is an error, as in RepRapFirmware.

Options:

- **(a)** A code with no handler is a warning, as in RepRapFirmware; correct `WRITING_SYSTEM_TESTS.md`.
- **(b)** Every unsupported code is an error; change the fallback and the scenarios that assert a warning.

Decision: (a). `WRITING_SYSTEM_TESTS.md` says a code with no handler asserts `Reply.IsWarning(CodeErrors.NotSupported)` and a declined form `Reply.IsError(CodeErrors.NotSupported)`, which the scenarios already do. A documentation change, not fragile.

## 18. "A pause from inside the job file runs out the queue, as in RepRapFirmware"

[rrf-differences.md](../../src/Documentation/articles/rrf-differences.md) section 7 listed that `M25`, `M226`, `M600` and `M601` from inside the job file run out the queue, as in RepRapFirmware. It states sameness, as a contrast with the asynchronous pause, so its tests ([PauseFromWithinTheFile](../../src/SystemTests/Scenarios/Behaviour/JobControl/SyncPauseTests.cs#L24), [M226AndM226P0](../../src/SystemTests/Scenarios/Behaviour/JobControl/SyncPauseTests.cs#L70), [M601ResumedWithM24P0](../../src/SystemTests/Scenarios/Behaviour/JobControl/SyncPauseTests.cs#L107), [M600RunsFilamentChangeMacro](../../src/SystemTests/Scenarios/Behaviour/JobControl/SyncPauseTests.cs#L140)) assert nothing that differs from RepRapFirmware.

Options:

- **(a)** Remove the bullet.
- **(b)** Keep it as a contrast with the pause bullet before it.

Decision: (a), the bullet is removed. A one-line documentation change, not fragile.
