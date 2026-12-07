# Questions for the maintainer

Decisions waiting for the maintainer, recorded by agents working without them, numbered after the last one (here and in [DECISIONS.md](DECISIONS.md)). Each gives its context, the options as a lettered list, the answer assumed meanwhile by its letter, and how difficult it is to implement and how fragile the result would be. Answered questions move to [DECISIONS.md](DECISIONS.md). The rules are in [AGENT_WORKFLOW.md](AGENT_WORKFLOW.md#questions-to-the-maintainer).

## 5. A board that refuses a spindle's output write

`M3`, `M4`, `M5`, `M568` and tool changes drive a spindle through `SpindleManager.DriveAsync`, which records the new `spindles[n].state` and `.current` and then writes the spindle's outputs one at a time, direction first. When a board refuses a write, the rest are not sent and the code fails with the board's error, but the model still shows the state and speed that were asked for. After a refused `M3 S5000` the model says the spindle turns forward at 5000 while it is stopped; after a refused `M4 S8000` on a spindle turning forward at 5000, the direction output may already be reversed with the old speed still applied, while the model says reverse at 8000. This breaks the rule that a code refused part-way leaves the model consistent with the boards. `M3M4M5Tests.ABoardRefusingASpindleWriteFailsTheCode` checks the reply and the writes, not the model. RRF has no equivalent, because its spindles drive only main board outputs.

Options:

- **(a)** Keep it as it is: the model shows what was asked for.
- **(b)** Record the new state and speed only once every write succeeded, and put the previous ones back on a refusal.
- **(c)** On a refusal, stop the spindle: record it as stopped and send the stop writes to whatever outputs accept them, then fail the code with the board's error.

Recommended: (c), because after a part-way failure the outputs are in an unknown mix, and stopped is the only state DSF can both record and try to make true. Assumed meanwhile: (a), left open by the maintainer, with a `TODO` in `SpindleManager.DriveAsync`. (b) and (c) are each a small change to `DriveAsync`, which every spindle code shares. (b) is fragile, since the outputs written before the refusal stay changed and the restored model can be wrong. (c) is not fragile, apart from a board that refuses the stop writes too, where the model says stopped without DSF knowing it.

## 6. What `M574 P"nil"` does

RRF's `SwitchEndstop::Configure` hands each port name to `IoPort::AssignPort`, which takes `nil` as no pin (`NoLogicalPin`) and claims nothing. So `M574 X1 S1 P"nil"` creates a switch endstop on X with one port that never reads triggered: it is reported as a low end switch on pin `nil`, `sensors.endstops[0]` exists, and a homing move on X never stops on it. Everywhere else in RRF and DSF, `nil` deletes: `M950 C"nil"` deletes the device and `M308 P"nil"` the sensor, and DSF calls it `IoPorts.NoPortName`. The wiki does not mention `P"nil"` for `M574`, and says `M574 X0` deletes an endstop and frees its inputs. DSF has no case for `nil` in `M574`: `IoPorts.TrySplitPort` reads it as a pin on board 0 and refuses it. `M574Tests.NilPortMakesASwitchWithNoPin` currently expects RRF's behaviour, as a known gap.

Options:

- **(a)** Follow RRF: `P"nil"` makes a switch endstop with no pin, no board is asked to watch anything, and it never triggers.
- **(b)** Keep DSF's refusal, as a port that does not name an expansion board.
- **(c)** Treat `P"nil"` as `M574 X0`: delete the axis' endstop and free its pins, as `nil` does in `M950` and `M308`.

Recommended: (c). AGENTS.md lets DSF follow RRF's convention where one code is the outlier, and a switch that can never trigger has no use. Assumed meanwhile: (a), which the scenario expects. (a) is a small change to the `M574` handler, but a pinless switch has to be handled in the report, in a `+` list of switches and in homing, which makes it the most fragile. (b) needs no change but leaves `nil` meaning something different here. (c) is a small change that reuses the position 0 path, and is not fragile; it would go in `rrf-differences.md` once implemented.
