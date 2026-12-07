# Questions for the maintainer

Decisions waiting for the maintainer, recorded by agents working without them, numbered after the last one (here and in [DECISIONS.md](DECISIONS.md)). Each gives its context, the options as a lettered list, the answer assumed meanwhile by its letter, and how difficult it is to implement and how fragile the result would be. Answered questions move to [DECISIONS.md](DECISIONS.md). The rules are in [AGENT_WORKFLOW.md](AGENT_WORKFLOW.md#questions-to-the-maintainer).

## 4. A board that refuses a new port for an existing `M308` sensor

`M308 S<n> P"<b>.<newport>"` on a sensor that already exists asks its board to move the sensor to the new port. Duet3Expansion's `IoPort::Allocate` (`src/Duet3Expansion/src/Hardware/IoPorts.cpp`) releases the old port before it looks up the new one, so when it refuses the new port the board's sensor is left with no port. DSF records nothing from a refused amendment, so `sensors.analog[n].port` still names the old port, and the model and the board disagree until the sensor is configured again. `M308Tests.M308KeepsTheSensorWhenItsBoardRefusesANewPort` pins the model keeping the old port and does not look at the board. RRF has the same mismatch, but does not show it because it reports a remote sensor's port as nothing.

Options:

- **(a)** Keep it as it is: the model keeps the old port and the board has none.
- **(b)** Fix it at the source: `IoPort::Allocate` looks up and claims the new port before it releases the old one, so a refusal leaves the board's sensor on its old port, as the model says. This also covers every other device whose port a board changes in place.
- **(c)** On a refusal, DSF sends the sensor's old configuration back to the board.
- **(d)** On a refusal, DSF deletes the sensor on the board and in the model.

Recommended: (b). Assumed meanwhile: (b); the scenario already expects what it produces. (b) is a small change to one Duet3Expansion function, and not fragile, but it changes when the old port is freed, so a port given back to itself (`P"<b>.<sameport>"`) has to keep working. (c) is a second CAN exchange that can fail in turn. (d) loses the user's sensor because of a typo.

## 5. A board that refuses a spindle's output write

`M3`, `M4`, `M5`, `M568` and tool changes drive a spindle through `SpindleManager.DriveAsync`, which records the new `spindles[n].state` and `.current` and then writes the spindle's outputs one at a time, direction first. When a board refuses a write, the rest are not sent and the code fails with the board's error, but the model still shows the state and speed that were asked for. After a refused `M3 S5000` the model says the spindle turns forward at 5000 while it is stopped; after a refused `M4 S8000` on a spindle turning forward at 5000, the direction output may already be reversed with the old speed still applied, while the model says reverse at 8000. This breaks the rule that a code refused part-way leaves the model consistent with the boards. `M3M4M5Tests.ABoardRefusingASpindleWriteFailsTheCode` checks the reply and the writes, not the model. RRF has no equivalent, because its spindles drive only main board outputs.

Options:

- **(a)** Keep it as it is: the model shows what was asked for.
- **(b)** Record the new state and speed only once every write succeeded, and put the previous ones back on a refusal.
- **(c)** On a refusal, stop the spindle: record it as stopped and send the stop writes to whatever outputs accept them, then fail the code with the board's error.

Recommended: (c), because after a part-way failure the outputs are in an unknown mix, and stopped is the only state DSF can both record and try to make true. Assumed meanwhile: (c), with a KnownGap scenario added once this is answered. (b) and (c) are each a small change to `DriveAsync`, which every spindle code shares. (b) is fragile, since the outputs written before the refusal stay changed and the restored model can be wrong. (c) is not fragile, apart from a board that refuses the stop writes too, where the model says stopped without DSF knowing it.
