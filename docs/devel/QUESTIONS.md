# Questions for the maintainer

Decisions about the code's implementation, its tests or its behaviour that are waiting for the maintainer, recorded by agents as they come up and numbered after the last one (here and in [DECISIONS.md](DECISIONS.md)). Each gives its context, the options as a lettered list, the answer assumed meanwhile by its letter, and how difficult it is to implement and how fragile the result would be. Answered questions move to [DECISIONS.md](DECISIONS.md). The rules are in [AGENT_WORKFLOW.md](AGENT_WORKFLOW.md#questions-to-the-maintainer).

## 5. A board that refuses a spindle's output write

`M3`, `M4`, `M5`, `M568` and tool changes drive a spindle through `SpindleManager.DriveAsync`, which records the new `spindles[n].state` and `.current` and then writes the spindle's outputs one at a time, direction first. When a board refuses a write, the rest are not sent and the code fails with the board's error, but the model still shows the state and speed that were asked for. After a refused `M3 S5000` the model says the spindle turns forward at 5000 while it is stopped; after a refused `M4 S8000` on a spindle turning forward at 5000, the direction output may already be reversed with the old speed still applied, while the model says reverse at 8000. This breaks the rule that a code refused part-way leaves the model consistent with the boards. `M3M4M5Tests.ABoardRefusingASpindleWriteFailsTheCode` checks the reply and the writes, not the model. RRF has no equivalent, because its spindles drive only main board outputs.

Options:

- **(a)** Keep it as it is: the model shows what was asked for.
- **(b)** Record the new state and speed only once every write succeeded, and put the previous ones back on a refusal.
- **(c)** On a refusal, stop the spindle: record it as stopped and send the stop writes to whatever outputs accept them, then fail the code with the board's error.

Recommended: (c), because after a part-way failure the outputs are in an unknown mix, and stopped is the only state DSF can both record and try to make true. Assumed meanwhile: (a), left open by the maintainer, with a `TODO` in `SpindleManager.DriveAsync`. (b) and (c) are each a small change to `DriveAsync`, which every spindle code shares. (b) is fragile, since the outputs written before the refusal stay changed and the restored model can be wrong. (c) is not fragile, apart from a board that refuses the stop writes too, where the model says stopped without DSF knowing it.

## 24. M111 P17 and accelerometer and closed loop data

RRF prints every buffer it receives under `M111 P17`, as raw bytes, accelerometer and closed loop data included ([CanInterface.cpp:1053](https://github.com/Duet3D/RepRapFirmware/blob/25ec27aec3420b730b2f558aa0564a40247503d2/src/CAN/CanInterface.cpp#L1053)). DSF logs each unsolicited message on the link's event thread ([LinkService.cs:770](../../src/DuetControlServer/Link/LinkService.cs#L770)), before routing it, and decodes it to JSON. An `M956` capture or an `M569.5` collection sends hundreds of 64-byte frames a second. Decoding each one and writing it to the console logger, whose queue blocks the writer once it is full, can delay the replies queued behind them on the same thread until requests time out. The samples are already in the CSV file the capture or collection writes. [CanDebug.Payload](../../src/DuetControlServer/Link/CanDebug.cs#L79) shows `AccelerometerData` and `ClosedLoopData` by their length only, which [CanDebugTests.BulkDataIsShownByItsLength](../../src/UnitTests/Link/CanDebugTests.cs) asserts. The effect on a real capture has not been measured.

Options:

- **(a)** Show accelerometer and closed loop data by their length only.
- **(b)** Decode them like every other message, as RRF prints them all.
- **(c)** Decode them, but log only one in so many while a capture runs, saying how many were left out.

Recommended: (a), because the decoded samples add nothing the CSV file does not hold and the cost falls on the thread that completes every CAN request. Assumed meanwhile: (a). Each option is a few lines in `CanDebug.Payload`; (c) needs a counter per message type and is the most fragile, since the right rate depends on the capture.

## 25. CAN traffic at the Debug log level

Before `M111 P17` logged CAN traffic, DuetControlServer wrote a line for each request it queued and each reply fragment it received at the Debug log level, and for each unsolicited message at Trace, whatever M111 had set. `M111 P17` replaces those lines ([LinkInterface.cs:346](../../src/DuetControlServer/Link/LinkInterface.cs#L346), [LinkService.cs:748](../../src/DuetControlServer/Link/LinkService.cs#L748), [LinkService.cs:770](../../src/DuetControlServer/Link/LinkService.cs#L770)), so with the flags cleared, as they are at start-up, no CAN traffic is logged at any level. Traffic before `M111 P17 S1` runs cannot be seen, so the line has to go at the start of `config.g` to show what `config.g` sends, and anything exchanged before `config.g` runs is never shown. RRF has only the M111 output.

Options:

- **(a)** Log CAN traffic only under `M111 P17`.
- **(b)** Also write the old one-line summaries at Debug when the CAN flags are cleared.
- **(c)** Write the full decoded lines at Debug when the CAN flags are cleared, and at Information when they are set.

Recommended: (a), because two switches for the same output is one more thing to explain, and `M111 P-1 S"debug"` already shows how a code was processed without it. Assumed meanwhile: (a), with the limit described in the [debug logging article](../../src/Documentation/articles/debug-logging.md#can-p17). (b) and (c) are each a small change at the three call sites. (c) would change `DebugFlags.Log`, which every module's debug output goes through, so it is better done for every module or not at all.
