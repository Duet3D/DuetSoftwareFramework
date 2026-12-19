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

## 34. RRF limits a G1 R move under G91 as a relative move

`G1 R<n>` makes the axes it names offsets from restore point n, and RRF tests for the restore point before `axesRelative`, so under `G91` the target is still the restore point plus the offset, not the current position plus the offset ([GCodes.cpp#L2422-L2433](https://github.com/Duet3D/RepRapFirmware/blob/25ec27aec3420b730b2f558aa0564a40247503d2/src/GCodes/GCodes.cpp#L2422-L2433)). The wiki describes R the same way in either mode. Whether a target past the axis limits is refused or cut short is then decided by `axesRelative` alone ([GCodes.cpp#L2666-L2676](https://github.com/Duet3D/RepRapFirmware/blob/25ec27aec3420b730b2f558aa0564a40247503d2/src/GCodes/GCodes.cpp#L2666-L2676)): the same `G1 R2 Z100` is refused under `G90` and silently cut short at the limit under `G91`, although in both modes it names the same absolute place. With `M564 S1`, a mistyped offset in a `tpost.g` that runs under `G91` moves to the limit instead of failing.

DSF reads the restore point in the same place ([MoveInterpreter.cs#L170](../../src/DuetControlServer/Motion/MoveInterpreter.cs#L170)) and passes `input.AxesRelative` to the limit check as RRF does ([MoveInterpreter.cs#L340](../../src/DuetControlServer/Motion/MoveInterpreter.cs#L340), [MoveInterpreter.cs#L900](../../src/DuetControlServer/Motion/MoveInterpreter.cs#L900)), which [G0G1Tests.InRelativeModeTheRestoredPositionIsLimited](../../src/SystemTests/Scenarios/Codes/Motion/G0G1Tests.cs#L422) pins.

The emulation bench shows it (`scripts/emulate.py run g1-restore-point-relative-limits.yaml --stack rrf`):

```yaml
name: g1 restore point relative limits
boards:
  1: EXP3HC
config: |
  M584 X1.0 Y1.1 Z1.2
  M92 X80 Y80 Z400
  M208 X0:200 Y0:200 Z0:150
  M564 H0 S1
  G92 X0 Y0 Z0
steps:
  - code: G1 X10 Y20 Z60 F6000
  - code: G60 S2
  - code: G1 X50 Y50 Z5
  - code: M400
  - note: absolute R move past the limit is refused
  - code: G1 R2 Z100
  - code: echo move.axes[2].userPosition
  - note: the same in relative mode is clamped
  - code: G91
  - code: G1 R2 Z100
  - code: M400
  - code: echo move.axes[2].userPosition, move.axes[2].machinePosition
  - code: G90
  - note: inches
  - code: G20
  - code: G1 R2 X1
  - code: M400
  - code: echo move.axes[0].userPosition
  - code: G21
```

RRF's capture. Restore point 2 is at X10 Y20 Z60 and Z's upper limit is 150:

```
    9.100000 > G1 R2 Z100
    9.140000 < error: G1: target position outside machine limits
    9.220000 > echo move.axes[2].userPosition
    9.260000 < 5.000
    9.340000 > G91
    9.480000 > G1 R2 Z100
    9.520000 < (empty)
   17.000000 > echo move.axes[2].userPosition, move.axes[2].machinePosition
   17.040000 < 150.000 150.000
```

Options:

- **(a)** Follow RRF: a `G1 R` under `G91` is limited as a relative move.
- **(b)** Limit a `G1 R` as an absolute move whatever the distance mode, since its target is absolute, and file an RRF issue.

Recommended: (b), because R names a place and a place past the limits should be refused as an absolute move's is. Assumed meanwhile: (a). (b) is a one-line change (pass `input.AxesRelative && restorePoint is null` to `LimitPosition`) and not fragile; it is a deviation for `rrf-differences.md` and the scenario changes to expect the refusal.

## 35. RRF ignores R on a special move

RRF reads R only when the move has no H, or H0 ([GCodes.cpp#L2292-L2305](https://github.com/Duet3D/RepRapFirmware/blob/25ec27aec3420b730b2f558aa0564a40247503d2/src/GCodes/GCodes.cpp#L2292-L2305)). `G1 H2 R2 Z0` moves Z's motor to 0 instead of to anything to do with the restore point, and `G1 H2 R9 Z2` is accepted though restore point 9 does not exist, where `G1 R9 Z2` is refused. A special move names motor positions, which a restore point does not hold, so R cannot be applied to one, but a user who adds `H2` to a restore move, for example to move a carriage whose axis is not homed, gets a move to the absolute motor position with no warning: the same mistake that made a `tpost.g` drive the bed into the nozzle when DSF ignored R altogether. The wiki's description of R does not say it is ignored with H.

DSF reads R only on the ordinary move's path, as RRF does ([MoveInterpreter.cs#L155](../../src/DuetControlServer/Motion/MoveInterpreter.cs#L155), [MoveInterpreter.cs#L221](../../src/DuetControlServer/Motion/MoveInterpreter.cs#L221)), which [G0G1Tests.ASpecialMoveIgnoresR](../../src/SystemTests/Scenarios/Codes/Motion/G0G1Tests.cs#L344) pins.

The emulation bench shows it (`scripts/emulate.py run g1-restore-point-special-move.yaml --stack rrf`):

```yaml
name: g1-restore-point-special-move
boards:
  1: EXP3HC
config: |
  M584 X1.0 Y1.1 Z1.2
  M92 X80 Y80 Z400
  M564 S0 H0
  G92 X0 Y0 Z0
steps:
  - code: G1 X10 Y20 Z60 F6000
  - code: G60 S2
  - code: G1 Z5
  - code: M400
  - code: G1 H2 R2 Z1
  - code: M400
  - code: echo move.axes[2].userPosition, move.axes[2].machinePosition
  - code: G1 H2 R9 Z2
  - code: M400
  - code: echo move.axes[2].userPosition, move.axes[2].machinePosition
  - code: G1 R9 Z2
```

RRF's capture. Restore point 2 is at Z60:

```
    9.100000 > G1 H2 R2 Z1
    9.540000 < (empty)
    9.740000 > echo move.axes[2].userPosition, move.axes[2].machinePosition
    9.780000 < 1.000 1.000
    9.860000 > G1 H2 R9 Z2
   10.140000 < (empty)
   10.340000 > echo move.axes[2].userPosition, move.axes[2].machinePosition
   10.380000 < 2.000 2.000
   10.460000 > G1 R9 Z2
   10.500000 < error: G1: bad restore point number
```

Options:

- **(a)** Follow RRF: ignore R on a special move.
- **(b)** Refuse a special move that has R, and file an RRF issue.
- **(c)** Check that R names a visible restore point on a special move too, and otherwise ignore it.

Recommended: (b), because a special move cannot do what R asks, and refusing it is what stops the move to the wrong place. Assumed meanwhile: (a). (b) and (c) are each a few lines in `MoveInterpreter.BuildRawMove` and not fragile; either is a deviation for `rrf-differences.md`, and the scenario changes to expect the refusal.
