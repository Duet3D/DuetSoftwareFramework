# Questions for the maintainer

Decisions about the code's implementation, its tests or its behaviour that are waiting for the maintainer, recorded by agents as they come up and numbered after the last one (here and in [DECISIONS.md](DECISIONS.md)). Each gives its context, the options as a lettered list, the answer assumed meanwhile by its letter, and how difficult it is to implement and how fragile the result would be. Answered questions move to [DECISIONS.md](DECISIONS.md). The rules are in [AGENT_WORKFLOW.md](AGENT_WORKFLOW.md#questions-to-the-maintainer).

## 5. A board that refuses a spindle's output write

`M3`, `M4`, `M5`, `M568` and tool changes drive a spindle through `SpindleManager.DriveAsync`, which records the new `spindles[n].state` and `.current` and then writes the spindle's outputs one at a time, direction first. When a board refuses a write, the rest are not sent and the code fails with the board's error, but the model still shows the state and speed that were asked for. After a refused `M3 S5000` the model says the spindle turns forward at 5000 while it is stopped; after a refused `M4 S8000` on a spindle turning forward at 5000, the direction output may already be reversed with the old speed still applied, while the model says reverse at 8000. This breaks the rule that a code refused part-way leaves the model consistent with the boards. `M3M4M5Tests.ABoardRefusingASpindleWriteFailsTheCode` checks the reply and the writes, not the model. RRF has no equivalent, because its spindles drive only main board outputs.

Options:

- **(a)** Keep it as it is: the model shows what was asked for.
- **(b)** Record the new state and speed only once every write succeeded, and put the previous ones back on a refusal.
- **(c)** On a refusal, stop the spindle: record it as stopped and send the stop writes to whatever outputs accept them, then fail the code with the board's error.

Recommended: (c), because after a part-way failure the outputs are in an unknown mix, and stopped is the only state DSF can both record and try to make true. Assumed meanwhile: (a), left open by the maintainer, with a `TODO` in `SpindleManager.DriveAsync`. (b) and (c) are each a small change to `DriveAsync`, which every spindle code shares. (b) is fragile, since the outputs written before the refusal stay changed and the restored model can be wrong. (c) is not fragile, apart from a board that refuses the stop writes too, where the model says stopped without DSF knowing it.

## 8. Bump the SPI protocol version for the header's master clock

The SPI transfer header's `masterClock` now carries the controller's step clock when the previous full transfer completed, read in DuetCANMaster's SPI interrupt, rather than when the controller armed the transfer; DuetRealtimeCore pairs it with its own timestamp of that previous transfer, checked by the sequence number. The wire layout is unchanged. `MessageFormats.h` says `ProtocolVersion` is incremented whenever the protocol details change, but recent changes to what a field means (a CAN request answered with one result code, an endstop watch the controller could not record) left it at 8. A mismatched pair still connects. An older DuetControlServer with this DuetCANMaster keeps rejecting the step-time fit, so endstop and probe stops are located when the report arrives rather than at their timestamp. This DuetControlServer with an older DuetCANMaster still synchronises, because the older firmware reads the clock as it arms the next transfer, just after the previous one completed.

Options:

- **(a)** Leave `ProtocolVersion` at 8, as for the recent changes to field meanings.
- **(b)** Bump it to 9 on both sides (`MessageFormats.h`, the C# and scripted-controller copies), so that a mismatched pair refuses to connect and asks for the firmware to be updated.

Recommended: (b), because the comment in `MessageFormats.h` asks for it and the failure one of the mismatches causes is silent. Assumed meanwhile: (a). Either is trivial to implement; (b) is not fragile, while (a) leaves a silent degradation for anyone updating one side only.
