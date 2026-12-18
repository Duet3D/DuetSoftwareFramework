# Questions for the maintainer

Decisions about the code's implementation, its tests or its behaviour that are waiting for the maintainer, recorded by agents as they come up and numbered after the last one (here and in [DECISIONS.md](DECISIONS.md)). Each gives its context, the options as a lettered list, the answer assumed meanwhile by its letter, and how difficult it is to implement and how fragile the result would be. Answered questions move to [DECISIONS.md](DECISIONS.md). The rules are in [AGENT_WORKFLOW.md](AGENT_WORKFLOW.md#questions-to-the-maintainer).

## 5. A board that refuses a spindle's output write

`M3`, `M4`, `M5`, `M568` and tool changes drive a spindle through `SpindleManager.DriveAsync`, which records the new `spindles[n].state` and `.current` and then writes the spindle's outputs one at a time, direction first. When a board refuses a write, the rest are not sent and the code fails with the board's error, but the model still shows the state and speed that were asked for. After a refused `M3 S5000` the model says the spindle turns forward at 5000 while it is stopped; after a refused `M4 S8000` on a spindle turning forward at 5000, the direction output may already be reversed with the old speed still applied, while the model says reverse at 8000. This breaks the rule that a code refused part-way leaves the model consistent with the boards. `M3M4M5Tests.ABoardRefusingASpindleWriteFailsTheCode` checks the reply and the writes, not the model. RRF has no equivalent, because its spindles drive only main board outputs.

Options:

- **(a)** Keep it as it is: the model shows what was asked for.
- **(b)** Record the new state and speed only once every write succeeded, and put the previous ones back on a refusal.
- **(c)** On a refusal, stop the spindle: record it as stopped and send the stop writes to whatever outputs accept them, then fail the code with the board's error.

Recommended: (c), because after a part-way failure the outputs are in an unknown mix, and stopped is the only state DSF can both record and try to make true. Assumed meanwhile: (a), left open by the maintainer, with a `TODO` in `SpindleManager.DriveAsync`. (b) and (c) are each a small change to `DriveAsync`, which every spindle code shares. (b) is fragile, since the outputs written before the refusal stay changed and the restored model can be wrong. (c) is not fragile, apart from a board that refuses the stop writes too, where the model says stopped without DSF knowing it.

## 46. Setting a workplace origin by the letter of a mapped axis

[Decision 29](DECISIONS.md) refuses a code that sets the user position of an axis the selected tool maps X, Y or Z onto, when it names the axis by its own letter. `G10 L2`, `G10 L20` and `M206` set an axis' origin rather than its position, so that decision does not cover them.

`G10 L20` works the origin out from the axis' own user position ([GetSetWorkplaceCoordinates](https://github.com/Duet3D/RepRapFirmware/blob/25ec27aec3420b730b2f558aa0564a40247503d2/src/GCodes/GCodes3.cpp#L182)), which does not follow the moves of X while X is mapped onto the axis. On the emulation bench, with X mapped onto U alone and U at 70 after `G1 X70`, RRF's `G10 L20 P2 U0` stores an origin of 50 for U, where U was when its own position was last brought into step ([RepRapFirmware#1386](https://github.com/Duet3D/RepRapFirmware/issues/1386) reports this alongside its request). DSF does the same calculation from the same position ([GCodeHandler.Tools.cs#L206](../../src/DuetControlServer/Codes/Handlers/GCodeHandler.Tools.cs#L206)). No scenario covers it.

```yaml
name: G10 L20 of an axis the tool maps X onto
boards:
  1: EXP3HC
config: |
  M584 X1.0 Y1.1 U1.2
  M92 X80 Y80 U80
  M208 X0:200 Y0:200 U0:200
  M563 P0 S"map" X3
  G92 X10 Y0 U50
steps:
  - code: T0 P0
  - code: G1 X70 F6000
  - code: M400
  - code: G10 L20 P2 U0
  - code: echo move.axes[3].machinePosition, move.axes[3].workplaceOffsets[1]
```

`G10 L2` and `M206` store the value they are given, which is right whatever the tool maps, and takes effect once the tool is deselected.

Options:

- **(a)** Refuse `G10 L20` as decision 29 refuses a move, and keep `G10 L2` and `M206`.
- **(b)** Follow RRF: accept all three, with the origin `G10 L20` stores depending on when U's own position was last brought into step.
- **(c)** Refuse all three.
- **(d)** Accept all three, and have `G10 L20` work U's origin out from where U is.

Recommended: (a), because `G10 L20 U` asks what U's position is to be called, and while the tool maps X onto U that is X's to say. Assumed meanwhile: (b), which is what DSF does. (a) is a small change that reuses decision 29's check, and not fragile. (c) is the same size, but refuses two codes that work. (d) is a small change too, but another place that has to undo the tool's offset and babystepping, so more fragile than (a).

## 47. A tool that maps X, Y or Z onto another of those three

`M563` accepts a tool that maps X, Y or Z onto another of those axes, such as `M563 P0 X1 Y0` to swap X and Y, as long as no axis is in two maps. RRF's `ToolOffsetTransform` leaves X, Y or Z unchanged unless its own letter maps onto it ([GCodes.cpp#L5010-L5013](https://github.com/Duet3D/RepRapFirmware/blob/25ec27aec3420b730b2f558aa0564a40247503d2/src/GCodes/GCodes.cpp#L5010-L5013)), so such a map silently does nothing: with that tool `G1 X10` moves no axis and replies with nothing, and `G92 X60` leaves both machine positions alone. DSF's transform has the same rule ([ToolTransform.Apply](../../src/DuetControlServer/Motion/ToolTransform.cs#L80)) and does the same on the bench, except that `G92 X60` homes Y, the axis X is mapped onto, where RRF homes X. No scenario covers it.

```yaml
name: a tool that swaps X and Y
boards:
  1: EXP3HC
config: |
  M584 X1.0 Y1.1
  M584 Z1.2
  M92 X80 Y80 Z400
  M208 X0:200 Y0:200 Z0:200
  M564 H0 S0
  M563 P0 S"swap" X1 Y0
steps:
  - code: T0 P0
  - code: G1 X10 F6000
  - code: M400
  - code: echo move.axes[0].machinePosition, move.axes[1].machinePosition
  - code: G92 X60
  - code: echo move.axes[0].homed, move.axes[1].homed, move.axes[0].machinePosition, move.axes[1].machinePosition
```

RRF's capture:

```
    3.280000 > G1 X10 F6000
    3.320000 < (empty)
    3.560000 < 0.00 0.00
    3.640000 > G92 X60
    3.820000 < true false 0.00 0.00
```

Options:

- **(a)** Make such a map work: an axis takes the coordinate of the letter mapped onto it, whichever axis it is, and is left alone only when no letter maps onto it. File an RRF issue.
- **(b)** Have `M563` refuse a tool that maps X, Y or Z onto another of those three, and file an RRF issue.
- **(c)** Follow RRF: accept the map and do nothing.

Recommended: (a), because `M563` already accepts the map and a tool mounted the other way round could use it. Assumed meanwhile: (c), which is what DSF does. (a) is a small change to `ToolTransform.Apply`, but a change to a transform every move goes through, so it needs unit tests of every kind of map. (b) is a small change to `M563` and not fragile.
