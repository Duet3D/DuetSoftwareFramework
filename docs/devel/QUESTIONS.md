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

## 32. RRF's G53 does not cancel babystepping or the Z hop of a retracted tool

RRF's `G53` adds the selected tool's offset for each named axis to the user position ([GCodes.cpp#L2433-L2436](https://github.com/Duet3D/RepRapFirmware/blob/25ec27aec3420b730b2f558aa0564a40247503d2/src/GCodes/GCodes.cpp#L2433-L2436), [MovementState::GetCurrentToolOffset](https://github.com/Duet3D/RepRapFirmware/blob/25ec27aec3420b730b2f558aa0564a40247503d2/src/Movement/RawMove.cpp#L409-L412)), so that `ToolOffsetTransform`'s subtraction of the offset cancels. The transform also adds the babystep of every axis and the Z hop of a retracted tool to its Z axes ([GCodes.cpp#L5015-L5019](https://github.com/Duet3D/RepRapFirmware/blob/25ec27aec3420b730b2f558aa0564a40247503d2/src/GCodes/GCodes.cpp#L5015-L5019)), and `G53` cancels neither, so a `G53` move ends that far from the machine position it names. The wiki says `G53` ignores "any coordinate offset of the workplace coordinate system currently in use, and also ... any tool offsets", which leaves babystepping and the Z hop open. Both are adjustments of where the machine goes that every move carries, rather than offsets of a coordinate system, so RRF's behaviour may be intended.

DSF does the same: the `G53` branch adds only the tool offset ([MoveInterpreter.cs#L173-L178](../../src/DuetControlServer/Motion/MoveInterpreter.cs#L173-L178)) and [ToolTransform.Apply](../../src/DuetControlServer/Motion/ToolTransform.cs#L89-L93) adds the babystep and Z hop. [G53Tests.G53KeepsTheBabystep](../../src/SystemTests/Scenarios/Codes/Motion/G53Tests.cs#L283) pins RRF's babystepping, and [G53Tests.G53KeepsTheZHopOfARetractedTool](../../src/SystemTests/Scenarios/Codes/Motion/G53Tests.cs#L306) its Z hop, a `KnownGap` while DSF has no firmware retraction.

The emulation bench reproduces both (`scripts/emulate.py run g53-babystep-zhop.yaml --stack rrf`):

```yaml
name: g53-babystep-zhop
boards:
  1: EXP3HC
config: |
  M584 X1.0 Z1.1 E1.2
  M92 X80 Z400 E420
  M302 P1
  M564 H0 S0
  M563 P0 D0 S"tool"
  G10 P0 Z-12.228
  M207 S1 F600 Z2
  G92 X0 Z20
steps:
  - code: T0 P0
  - code: G53 G1 Z5 F600
  - code: M400
  - code: echo move.axes[2].userPosition, move.axes[2].machinePosition
  - note: babystepping
  - code: M290 S0.5
  - code: G53 G1 Z5
  - code: M400
  - code: echo move.axes[2].babystep, move.axes[2].userPosition, move.axes[2].machinePosition
  - code: M290 R0 S0
  - note: the Z hop of a retracted tool
  - code: G10
  - code: G53 G1 Z5
  - code: M400
  - code: echo tools[0].isRetracted, move.axes[2].userPosition, move.axes[2].machinePosition
  - code: G11
  - code: M400
  - code: echo move.axes[2].userPosition, move.axes[2].machinePosition
```

RRF's capture. `G53 G1 Z5` reaches machine Z5 with the tool's Z offset cancelled, but with a babystep of 0.5 it reaches 5.5, and with the tool retracted under a 2 mm hop it reaches 7 until `G11`:

```
    4.900000 > echo move.axes[2].userPosition, move.axes[2].machinePosition
    4.940000 < -7.228 5.000
    5.160000 > G53 G1 Z5
    5.400000 > echo move.axes[2].babystep, move.axes[2].userPosition, move.axes[2].machinePosition
    5.440000 < 0.500 -7.228 5.500
    5.780000 > G53 G1 Z5
    6.140000 > echo tools[0].isRetracted, move.axes[2].userPosition, move.axes[2].machinePosition
    6.180000 < true -7.228 7.000
    6.260000 > G11
    6.760000 > echo move.axes[2].userPosition, move.axes[2].machinePosition
    6.800000 < -7.228 5.000
```

Options:

- **(a)** Follow RRF: `G53` cancels the tool offset only, and babystepping and the Z hop apply as to any move.
- **(b)** `G53` cancels babystepping and the Z hop as well, reaching the machine position it names exactly.
- **(c)** `G53` cancels babystepping but keeps the Z hop, which `G11` takes off again.

Recommended: (a), as babystepping and the Z hop are meant to follow every move until they are undone, and a `G53` move in a tool change or parking macro that dropped them would leave the next ordinary move to put them back. Assumed meanwhile: (a). (b) and (c) are each a small change to the `G53` branch of `MoveInterpreter.BuildRawMove`, which would subtract the babystep (and for (b) the actual Z hop on the tool's Z axes) from the user position. They are not fragile in themselves, but the reported user position would then move by the babystep or hop, and `M290` reports would no longer match where a `G53` move went.

## 33. RRF's G53 with a tool that maps an axis letter

RRF's `G53` adds the selected tool's offset for the axis the code names to the user position ([GCodes.cpp#L2433-L2436](https://github.com/Duet3D/RepRapFirmware/blob/25ec27aec3420b730b2f558aa0564a40247503d2/src/GCodes/GCodes.cpp#L2433-L2436)). `ToolOffsetTransform` gives each axis of the letter's map the letter's coordinate less that axis' own offset ([GCodes.cpp#L5015-L5025](https://github.com/Duet3D/RepRapFirmware/blob/25ec27aec3420b730b2f558aa0564a40247503d2/src/GCodes/GCodes.cpp#L5015-L5025)). Where a tool maps a letter onto another axis, the two offsets differ and `G53` does not reach the machine position it names:

- With a tool that maps X onto U alone, `G53 G1 X20` sends U to 20 plus the tool's X offset less its U offset, and leaves the axis lettered X alone. An IDEX machine's second tool usually has its offset in U and none in X, so a `G53 G1 X…` in its tool change macro misses by the U offset, which is the bug this fix is about on a single-carriage machine.
- With a duplication tool (`M563 P1 X0:3`), `G53 G1 X20` sends X to 20 and U to 20 plus the X offset less the U offset.
- `G53 G1 U…` names U itself and reaches its machine position, because the code names U explicitly and its own offset is cancelled.

The wiki says `G53` ignores "any tool offsets" ([G-code dictionary](https://docs.duet3d.com/User_manual/Reference/Gcodes#g53-use-machine-coordinates)), which RRF does only where each letter drives its own axis; [WIKI_INACCURACIES.md](WIKI_INACCURACIES.md#g53-use-machine-coordinates) records it.

DSF does the same ([MoveInterpreter.cs#L173-L178](../../src/DuetControlServer/Motion/MoveInterpreter.cs#L173-L178), [ToolTransform.Apply](../../src/DuetControlServer/Motion/ToolTransform.cs#L89-L105)), pinned by [G53Tests.G53XWithXMappedOntoUCancelsTheXOffset](../../src/SystemTests/Scenarios/Codes/Motion/G53Tests.cs#L343), [G53Tests.G53UWithXMappedOntoUReachesTheMachinePosition](../../src/SystemTests/Scenarios/Codes/Motion/G53Tests.cs#L362) and [G53Tests.G53XWithADuplicationToolCancelsTheXOffset](../../src/SystemTests/Scenarios/Codes/Motion/G53Tests.cs#L386). Question 29 is the same mismatch between a letter and the axes its map drives, for `G92`.

The emulation bench reproduces it (`scripts/emulate.py run g53-mapped-tool.yaml --stack rrf`):

```yaml
name: g53-mapped-tool
boards:
  1: EXP3HC
config: |
  M584 X1.0 Y1.1 U1.2
  M92 X80 Y80 U80
  M564 H0 S0
  M563 P0 S"map" X3
  G10 P0 X5 U7
  M563 P1 S"dup" X0:3
  G10 P1 X5 U7
steps:
  - code: G92 X0 Y0 U50
  - note: tool 0 maps X onto U
  - code: T0 P0
  - code: G53 G1 X20 F6000
  - code: M400
  - code: echo move.axes[0].machinePosition, move.axes[3].machinePosition
  - code: G53 G1 U30
  - code: M400
  - code: echo move.axes[0].machinePosition, move.axes[3].machinePosition
  - note: tool 1 drives X and U together
  - code: T-1 P0
  - code: G53 G1 X0 U50
  - code: M400
  - code: T1 P0
  - code: G53 G1 X20
  - code: M400
  - code: echo move.axes[0].machinePosition, move.axes[3].machinePosition
```

RRF's capture. With tool 0, `G53 G1 X20` sends U to 18 and `G53 G1 U30` sends it to 30; with tool 1, `G53 G1 X20` sends X to 20 and U to 18:

```
    3.300000 > G53 G1 X20 F6000
    3.900000 > echo move.axes[0].machinePosition, move.axes[3].machinePosition
    3.940000 < 0.00 18.000
    4.020000 > G53 G1 U30
    4.420000 > echo move.axes[0].machinePosition, move.axes[3].machinePosition
    4.460000 < 0.00 30.000
    5.340000 > G53 G1 X20
    5.940000 > echo move.axes[0].machinePosition, move.axes[3].machinePosition
    5.980000 < 20.000 18.000
```

Options:

- **(a)** Follow RRF: `G53` cancels the named letter's offset, whichever axes the letter drives.
- **(b)** `G53` cancels each driven axis' own offset, so every axis the letter maps onto reaches the named machine position: the tool transform is told which axes `G53` positions and leaves their tool offsets out. The user position then has no single value for a duplication tool whose carriages have different offsets, and would be the mean as `ToolOffsetInverseTransform` reports it, as in question 29.
- **(c)** `G53` ignores the tool's map as well as its offsets, so `G53 G1 X20` moves the axis lettered X to 20, as with no tool selected.
- **(d)** As (a), and file an RRF issue asking which of (b) and (c) RRF intends.

Recommended: (d), then whichever RRF answers, because (b) and (c) each make sense for an IDEX machine and RRF's current behaviour suits neither. Assumed meanwhile: (a). (b) is a moderate change to `ToolTransform.Apply` and the `G53` branch of `MoveInterpreter.BuildRawMove`; it is fragile where the user position read back after a `G53` move is not the one the next move is measured from. (c) is a small change to how `BuildRawMove` picks the axes for the transform, and not fragile, but it moves a carriage the selected tool does not use.
