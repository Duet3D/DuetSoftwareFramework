# Questions for the maintainer

Decisions about the code's implementation, its tests or its behaviour that are waiting for the maintainer, recorded by agents as they come up and numbered after the last one (here and in [DECISIONS.md](DECISIONS.md)). Each gives its context, the options as a lettered list, the answer assumed meanwhile by its letter, and how difficult it is to implement and how fragile the result would be. Answered questions move to [DECISIONS.md](DECISIONS.md). The rules are in [AGENT_WORKFLOW.md](AGENT_WORKFLOW.md#questions-to-the-maintainer).

## 5. A board that refuses a spindle's output write

`M3`, `M4`, `M5`, `M568` and tool changes drive a spindle through `SpindleManager.DriveAsync`, which records the new `spindles[n].state` and `.current` and then writes the spindle's outputs one at a time, direction first. When a board refuses a write, the rest are not sent and the code fails with the board's error, but the model still shows the state and speed that were asked for. After a refused `M3 S5000` the model says the spindle turns forward at 5000 while it is stopped; after a refused `M4 S8000` on a spindle turning forward at 5000, the direction output may already be reversed with the old speed still applied, while the model says reverse at 8000. This breaks the rule that a code refused part-way leaves the model consistent with the boards. `M3M4M5Tests.ABoardRefusingASpindleWriteFailsTheCode` checks the reply and the writes, not the model. RRF has no equivalent, because its spindles drive only main board outputs.

Options:

- **(a)** Keep it as it is: the model shows what was asked for.
- **(b)** Record the new state and speed only once every write succeeded, and put the previous ones back on a refusal.
- **(c)** On a refusal, stop the spindle: record it as stopped and send the stop writes to whatever outputs accept them, then fail the code with the board's error.

Recommended: (c), because after a part-way failure the outputs are in an unknown mix, and stopped is the only state DSF can both record and try to make true. Assumed meanwhile: (a), left open by the maintainer, with a `TODO` in `SpindleManager.DriveAsync`. (b) and (c) are each a small change to `DriveAsync`, which every spindle code shares. (b) is fragile, since the outputs written before the refusal stay changed and the restored model can be wrong. (c) is not fragile, apart from a board that refuses the stop writes too, where the model says stopped without DSF knowing it.

## 23. M111 F, the size of a debug buffer DSF does not have

RRF's `M111 F` sets the size of the ISR debug buffer and refuses a size that is not a power of 2 with "F must be a power of 2" ([RepRap.cpp:1114](https://github.com/Duet3D/RepRapFirmware/blob/25ec27aec3420b730b2f558aa0564a40247503d2/src/Platform/RepRap.cpp#L1114), [Platform::SetDebugBufferSize](https://github.com/Duet3D/RepRapFirmware/blob/25ec27aec3420b730b2f558aa0564a40247503d2/src/Platform/Platform.cpp#L397)). F also counts as a parameter seen, so `M111 F256` with no P clears every module and reports. DSF writes its debug lines to its log and the native engine's through the link's event ring, so there is no buffer for F to size. [MCodeHandler.cs:1366](../../src/DuetControlServer/Codes/Handlers/MCodeHandler.cs#L1366) checks F as RRF does and otherwise ignores it, which [M111Tests.FIsCheckedButSizesNothing](../../src/SystemTests/Scenarios/Codes/General/M111Tests.cs) asserts.

Options:

- **(a)** Check F as RRF does, refusing a size that is not a power of 2, and otherwise ignore it apart from counting it as seen.
- **(b)** Refuse F as not supported.
- **(c)** Accept any F silently, counting it as seen.

Recommended: (a), so a config file written for RRF behaves the same and a bad value is still caught. Assumed meanwhile: (a). Each option is a one-line change in `HandleDebugLevelAsync` and none is fragile; (b) would break config files that set F.
