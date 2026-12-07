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
