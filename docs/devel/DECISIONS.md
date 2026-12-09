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

## 20. Negative values: an extruder's refused, an axis' raised to the minimum

[rrf-differences.md section 3.1](../../src/Documentation/articles/rrf-differences.md) has DSF refuse a negative extruder value in `M92`, `M201`, `M203`, `M205`, `M350`, `M566`, `M906`, `M913` and `M917`. For `M201`, `M203`, `M205`, `M566`, `M913` and `M917` RepRapFirmware raises a negative axis value and a negative extruder value alike to the minimum (for example [Move::SetInstantDv](https://github.com/Duet3D/RepRapFirmware/blob/25ec27aec3420b730b2f558aa0564a40247503d2/src/Movement/Move2.cpp#L182-L184)), and DSF still raises a negative axis value ([MCodeHandler.Motion.cs:174](../../src/DuetControlServer/Codes/Handlers/MCodeHandler.Motion.cs#L174)) while refusing an extruder's ([MCodeHandler.Motion.cs:188](../../src/DuetControlServer/Codes/Handlers/MCodeHandler.Motion.cs#L188)), as [M201Tests.M201RefusesANegativeExtruderValue](../../src/SystemTests/Scenarios/Codes/Motion/M201Tests.cs#L85) asserts. So one code treats the two differently where RepRapFirmware does not. On the emulation bench RepRapFirmware gives an extruder 0.01 steps/mm for `M92 E-100`, 0.1 for `M201 E-100`, 30 for `M203 E-100`, 6.0 for `M566 E-60`, and 0 % for `M913 E-10` and `M917 E-10`; it stores `M906 E-100` as -100 mA, and `M350 E-1:64` skips extruder 0 and sets extruder 1 with no error.

Options:

- **(a)** Refuse a negative value for an axis too, in every code that refuses one for an extruder.
- **(b)** Raise a negative extruder value to the minimum, as RepRapFirmware does, and refuse only where RepRapFirmware stores a negative value (`M906`) or skips it silently (`M350`).
- **(c)** Keep it as it is.

Decision: (a). A negative axis value is refused wherever a negative extruder value is, in `M201`, `M203`, `M205`, `M566`, `M913` and `M917`. A one-line reader change in each handler's axis branch, not fragile.

## 21. `G28` naming a hidden axis runs that axis' macro

RepRapFirmware's `G28` takes the letter of a hidden axis ([GCodes.cpp:3741](https://github.com/Duet3D/RepRapFirmware/blob/25ec27aec3420b730b2f558aa0564a40247503d2/src/GCodes/GCodes.cpp#L3741)) but looks for its macro only among the visible axes ([Kinematics.cpp:190](https://github.com/Duet3D/RepRapFirmware/blob/25ec27aec3420b730b2f558aa0564a40247503d2/src/Movement/Kinematics/Kinematics.cpp#L190)). It finds none, so it answers "Must home axes [XY] before homing [U]" while X or Y is unhomed, and "Homing file  not found", with an empty name, once they are homed ([GCodes4.cpp:385](https://github.com/Duet3D/RepRapFirmware/blob/25ec27aec3420b730b2f558aa0564a40247503d2/src/GCodes/GCodes4.cpp#L385)). Seen on the emulation bench with U hidden by `M584 U0.3 P3`, and on a machine running 3.6.3 with a hidden A, where it also logged "Timeout while waiting for macro file  (channel HTTP)". DSF runs `home<letter>.g` for the axis ([KinematicsEngine.cs:885](../../src/DuetControlServer/Motion/Kinematics/KinematicsEngine.cs#L885)).

Options:

- **(a)** Run `home<letter>.g` for a named hidden axis, as for a visible one, and record the difference.
- **(b)** Answer as RepRapFirmware does.
- **(c)** Leave it untested until the bug is reported to RepRapFirmware.

Decision: (a). [G28Tests.G28NamingAHiddenAxisRunsItsMacro](../../src/SystemTests/Scenarios/Codes/Probes/G28Tests.cs) is marked `[RrfDifference]` and listed in [rrf-differences.md section 2.5](../../src/Documentation/articles/rrf-differences.md). DSF already behaves this way, so nothing to implement and nothing fragile.

## 22. A polar machine homes with `homex.g` and `homey.g`

RepRapFirmware's `PolarKinematics::GetHomingFileName` renames `homex.g` to `homeradius.g` and `homey.g` to `homebed.g` only when the default has refused to name a macro ([PolarKinematics.cpp:263](https://github.com/Duet3D/RepRapFirmware/blob/25ec27aec3420b730b2f558aa0564a40247503d2/src/Movement/Kinematics/PolarKinematics.cpp#L263)), where `ScaraKinematics` renames when the default has named one. So a polar `G28 X` runs `homex.g` and `G28 Y` runs `homey.g`, as seen on the emulation bench, and the polar macros are never run. Tony considers it likely a RepRapFirmware bug. DSF runs `homeradius.g` for X and `homey.g` for Y ([PolarKinematicsEngine.cs:431](../../src/DuetControlServer/Motion/Kinematics/PolarKinematicsEngine.cs#L431)).

Options:

- **(a)** Run `homeradius.g` for X and `homebed.g` for Y, the macros RepRapFirmware names for polar machines, and record the difference.
- **(b)** Run `homex.g` and `homey.g`, as RepRapFirmware does.
- **(c)** Keep DSF as it is.

Decision: (b), revised from (a). `homeradius.g` and `homebed.g` go away, as they did in RepRapFirmware 15406eb0f (issue #1355), so this is parity rather than a difference. [G28Tests.APolarMachineHomesTheTurntableWithHomey](../../src/SystemTests/Scenarios/Codes/Probes/G28Tests.cs) passes and [G28Tests.APolarMachineHomesTheRadiusWithHomex](../../src/SystemTests/Scenarios/Codes/Probes/G28Tests.cs) is a known gap until `PolarKinematicsEngine.GetHomingFileName` no longer names `homeradius.g`.
