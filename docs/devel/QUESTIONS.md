# Questions for the maintainer

Decisions about the code's implementation, its tests or its behaviour that are waiting for the maintainer, recorded by agents as they come up and numbered after the last one (here and in [DECISIONS.md](DECISIONS.md)). Each gives its context, the options as a lettered list, the answer assumed meanwhile by its letter, and how difficult it is to implement and how fragile the result would be. Answered questions move to [DECISIONS.md](DECISIONS.md). The rules are in [AGENT_WORKFLOW.md](AGENT_WORKFLOW.md#questions-to-the-maintainer).

## 5. A board that refuses a spindle's output write

`M3`, `M4`, `M5`, `M568` and tool changes drive a spindle through `SpindleManager.DriveAsync`, which records the new `spindles[n].state` and `.current` and then writes the spindle's outputs one at a time, direction first. When a board refuses a write, the rest are not sent and the code fails with the board's error, but the model still shows the state and speed that were asked for. After a refused `M3 S5000` the model says the spindle turns forward at 5000 while it is stopped; after a refused `M4 S8000` on a spindle turning forward at 5000, the direction output may already be reversed with the old speed still applied, while the model says reverse at 8000. This breaks the rule that a code refused part-way leaves the model consistent with the boards. `M3M4M5Tests.ABoardRefusingASpindleWriteFailsTheCode` checks the reply and the writes, not the model. RRF has no equivalent, because its spindles drive only main board outputs.

Options:

- **(a)** Keep it as it is: the model shows what was asked for.
- **(b)** Record the new state and speed only once every write succeeded, and put the previous ones back on a refusal.
- **(c)** On a refusal, stop the spindle: record it as stopped and send the stop writes to whatever outputs accept them, then fail the code with the board's error.

Recommended: (c), because after a part-way failure the outputs are in an unknown mix, and stopped is the only state DSF can both record and try to make true. Assumed meanwhile: (a), left open by the maintainer, with a `TODO` in `SpindleManager.DriveAsync`. (b) and (c) are each a small change to `DriveAsync`, which every spindle code shares. (b) is fragile, since the outputs written before the refusal stay changed and the restored model can be wrong. (c) is not fragile, apart from a board that refuses the stop writes too, where the model says stopped without DSF knowing it.

## 29. RRF's G92 with a tool that maps an axis letter

RRF's `G92` writes the user positions it is given and then runs every axis back through `ToolOffsetTransform` with no axis named explicitly ([GCodes3.cpp#L116](https://github.com/Duet3D/RepRapFirmware/blob/25ec27aec3420b730b2f558aa0564a40247503d2/src/GCodes/GCodes3.cpp#L116), [ToolOffsetTransform](https://github.com/Duet3D/RepRapFirmware/blob/25ec27aec3420b730b2f558aa0564a40247503d2/src/GCodes/GCodes.cpp#L4994-L5029)), then sets every motor from the result ([MovementState::SetNewPositionOfOwnedAxes](https://github.com/Duet3D/RepRapFirmware/blob/25ec27aec3420b730b2f558aa0564a40247503d2/src/Movement/RawMove.cpp#L439-L457)). It marks as homed the axes the code names ([GCodes3.cpp#L127](https://github.com/Duet3D/RepRapFirmware/blob/25ec27aec3420b730b2f558aa0564a40247503d2/src/GCodes/GCodes3.cpp#L127)). With no tool, or a tool that maps each letter to its own axis, that is the same as setting the named axes. With a tool that maps a letter onto other axes it is not:

- With a duplication tool (`M563 P0 X0:3`) and the two carriages apart, a `G92` naming any axis gives both carriages the tool's X, which is the mean of the two, without moving either. Every later move is off by the difference on both carriages.
- With a tool that maps X onto U alone, `G92 U20` changes U's reported user position and leaves its motor where it was, because the transform takes U's coordinate from X. The next `G1 U…` is measured from the old position. `G1 U…` itself reads U's own coordinate, because `DoStraightMove` passes the axes it names as explicit ([GCodes.cpp#L2633](https://github.com/Duet3D/RepRapFirmware/blob/25ec27aec3420b730b2f558aa0564a40247503d2/src/GCodes/GCodes.cpp#L2633)).
- With the same tool, `G92 X60` sets U and marks X homed. X's motor position did not change and U's, which it did set, is not marked homed.

DSF sets the machine positions of the axes the code names and of the axes the named letters map onto, reading a named axis from its own coordinate as a `G1` does, and homes those axes ([ToolTransform.AxesPositionedBy](../../src/DuetControlServer/Motion/ToolTransform.cs#L203), [MoveInterpreter.SetPosition](../../src/DuetControlServer/Motion/MoveInterpreter.cs#L920-L948), [GCodeHandler.cs#L651](../../src/DuetControlServer/Codes/Handlers/GCodeHandler.cs#L651)). Without a mapping tool this is RRF's behaviour. [G92Tests.G92LeavesTheAxesOfAToolsMapAloneWhenItDoesNotNameThem](../../src/SystemTests/Scenarios/Codes/Motion/G92Tests.cs#L824), [G92Tests.G92SetsAnAxisAToolMapsXOntoByItsOwnLetter](../../src/SystemTests/Scenarios/Codes/Motion/G92Tests.cs#L793) and [G92Tests.G92HomesTheAxisAToolMapsXOnto](../../src/SystemTests/Scenarios/Codes/Motion/G92Tests.cs#L770) pin it, and `rrf-differences.md` lists it under this question's number.

The emulation bench reproduces all three (`scripts/emulate.py run g92-mapped-tool.yaml --stack rrf`):

```yaml
name: g92-mapped-tool
boards:
  1: EXP3HC
config: |
  M584 X1.0 Y1.1 U1.2
  M92 X80 Y80 U80
  M208 X0:200 Y0:200 U0:200
  M564 S0 H0
steps:
  - code: G92 X10 Y0 U50
  - note: tool 0 drives X and U together, selected without its macros
  - code: M563 P0 S"dup" X0:3
  - code: T0 P0
  - code: echo move.axes[0].userPosition, move.axes[0].machinePosition, move.axes[3].userPosition, move.axes[3].machinePosition
  - code: G92 Y5
  - code: echo move.axes[0].userPosition, move.axes[0].machinePosition, move.axes[3].userPosition, move.axes[3].machinePosition
  - code: G1 X40 F6000
  - code: M400
  - code: echo move.axes[0].machinePosition, move.axes[3].machinePosition
  - note: tool 1 maps X onto U alone
  - code: T-1 P0
  - code: G92 X10 U50
  - code: M563 P1 S"map" X3
  - code: T1 P0
  - code: echo move.axes[0].userPosition, move.axes[0].machinePosition, move.axes[3].userPosition, move.axes[3].machinePosition
  - code: G92 U20
  - code: echo move.axes[0].userPosition, move.axes[0].machinePosition, move.axes[3].userPosition, move.axes[3].machinePosition
  - code: G1 U30 F6000
  - code: M400
  - code: echo move.axes[0].machinePosition, move.axes[3].userPosition, move.axes[3].machinePosition
  - note: which axes G92 X homes with X mapped onto U
  - code: M18
  - code: echo move.axes[0].homed, move.axes[3].homed
  - code: G92 X60
  - code: echo move.axes[0].homed, move.axes[3].homed, move.axes[0].machinePosition, move.axes[3].machinePosition
```

RRF's capture. After `G92 Y5`, X and U are both at 30 though neither moved, and `G1 X40` moves each by 10 mm. `G92 U20` leaves U's machine position at 50, and `G1 U30` moves U 20 mm down. `G92 X60` homes X, whose machine position stays 10, and not U:

```
    3.460000 < 30.000 10.000 50.000 50.000
    3.540000 > G92 Y5
    3.720000 < 30.000 30.000 50.000 30.000
    3.800000 > G1 X40 F6000
    3.810000 CAN 0->1 MovementLinearShaped {...,"PerDrive":[{"Steps":800,...},{"Steps":0,...},{"Steps":800,...},...],...}
    4.940000 < 50.000 10.000 50.000 50.000
    5.020000 > G92 U20
    5.200000 < 50.000 10.000 20.000 50.000
    5.280000 > G1 U30 F6000
    5.290000 CAN 0->1 MovementLinearShaped {...,"PerDrive":[{"Steps":0,...},{"Steps":0,...},{"Steps":-1600,...},...],...}
    6.060000 < false false
    6.140000 > G92 X60
    6.320000 < true false 10.000 60.000
```

Options:

- **(a)** Keep DSF's behaviour and file an RRF issue to link from its `rrf-differences.md` bullet.
- **(b)** Keep DSF's behaviour without an RRF issue.
- **(c)** Follow RRF: transform every axis, and home the axes named.

Recommended: (a). Assumed meanwhile: (b). (a) is a documentation change. (c) is a small change to `MoveInterpreter.SetPosition` and the handler and not fragile in itself, but it loses the position of a carriage the code did not name.

## 30. RRF's G92 converts a rotary axis from inches under G20

RRF reads every `G92` value with `GetDistance`, which multiplies by 25.4 under `G20` whatever the axis ([GCodes3.cpp#L95](https://github.com/Duet3D/RepRapFirmware/blob/25ec27aec3420b730b2f558aa0564a40247503d2/src/GCodes/GCodes3.cpp#L95)). Its moves take a rotary axis in degrees whatever `G20` says ([GCodes.cpp#L2400-L2409](https://github.com/Duet3D/RepRapFirmware/blob/25ec27aec3420b730b2f558aa0564a40247503d2/src/GCodes/GCodes.cpp#L2400-L2409)), so `G92 A1` under `G20` makes A 25.4°, and a following `G1 A2` turns A back by 23.4°. RRF's `G10 L2` and `G10 L20` do the same with a rotary axis' origin, and DSF already takes those in degrees ([G10Tests.G10L2FollowsTheDistanceUnits](../../src/SystemTests/Scenarios/Codes/Tools/G10Tests.cs#L300)).

DSF takes a rotary axis' `G92` value in degrees ([GCodeHandler.cs#L616](../../src/DuetControlServer/Codes/Handlers/GCodeHandler.cs#L616)), pinned by [G92Tests.G92TakesARotaryAxisInDegreesUnderG20](../../src/SystemTests/Scenarios/Codes/Motion/G92Tests.cs#L227); `rrf-differences.md` lists it under this question's number.

The emulation bench reproduces it (`scripts/emulate.py run g92-rotary-inches.yaml --stack rrf`):

```yaml
name: g92-rotary-inches
boards:
  1: EXP3HC
config: |
  M584 X1.0 A1.1
  M92 X80 A10
  M564 S0 H0
steps:
  - code: G20
  - code: G92 A1
  - code: echo move.axes[3].userPosition, move.axes[3].machinePosition
  - note: G1 takes A in degrees under G20
  - code: G1 A2 F600
  - code: M400
  - code: echo move.axes[3].userPosition, move.axes[3].machinePosition
```

RRF makes A 25.4, and `G1 A2` turns it by −234 steps, −23.4° at 10 steps per degree:

```
    3.120000 > G92 A1
    3.300000 < 25.400 25.400
    3.380000 > G1 A2 F600
    3.390000 CAN 0->1 MovementLinearShaped {...,"PerDrive":[{"Steps":0,...},{"Steps":-234,...},...],...}
    5.940000 < 2.000 2.000
```

Options:

- **(a)** Take a rotary axis' `G92` value in degrees, as moves and DSF's `G10 L2` do, and file an RRF issue covering `G92` and `G10 L2`/`L20`.
- **(b)** Take it in degrees without an RRF issue.
- **(c)** Follow RRF: convert it from inches.

Recommended: (a). Assumed meanwhile: (b). (a) is a documentation change. (c) is a one-line change and not fragile, but leaves `G92` and `G1` disagreeing about the unit.

## 31. RRF's G92 refused part-way leaves the user position changed

RRF assigns each axis' user position as it reads it ([GCodes3.cpp#L95-L97](https://github.com/Duet3D/RepRapFirmware/blob/25ec27aec3420b730b2f558aa0564a40247503d2/src/GCodes/GCodes3.cpp#L95-L97)) and reads E afterwards ([GCodes3.cpp#L105](https://github.com/Duet3D/RepRapFirmware/blob/25ec27aec3420b730b2f558aa0564a40247503d2/src/GCodes/GCodes3.cpp#L105)). If E has no value, reading it throws: the code is refused, but the axes before it already have their new user positions, and `SetNewPositionOfOwnedAxes` never runs. The reported position is then the new one while the motors are where they were, and the next move is measured from the new one.

DSF reads every value before setting any, so a refused `G92` changes nothing ([GCodeHandler.cs#L605](../../src/DuetControlServer/Codes/Handlers/GCodeHandler.cs#L605)), pinned by [G92Tests.G92RefusedForTheExtruderValueChangesNoAxis](../../src/SystemTests/Scenarios/Codes/Motion/G92Tests.cs#L252); `rrf-differences.md` lists it under this question's number.

The emulation bench reproduces it (`scripts/emulate.py run g92-missing-e-value.yaml --stack rrf`):

```yaml
name: g92-missing-e-value
boards:
  1: EXP3HC
config: |
  M584 X1.0 Y1.1
  M92 X80 Y80
  M564 S0 H0
steps:
  - code: G92 X0
  - code: G92 X10 E
  - code: echo move.axes[0].userPosition, move.axes[0].machinePosition
  - note: X is 10 mm from where the motors are
  - code: G1 X20 F6000
  - code: M400
  - code: echo move.axes[0].userPosition, move.axes[0].machinePosition
```

RRF refuses `G92 X10 E` but reports X at 10 with its machine position 0, and `G1 X20` then moves 20 mm (1600 steps at 80 steps per mm):

```
    3.120000 > G92 X10 E
    3.160000 < error: at column 10: G92: expected number after 'E'
    3.280000 < 10.000 0.00
    3.360000 > G1 X20 F6000
    3.370000 CAN 0->1 MovementLinearShaped {...,"PerDrive":[{"Steps":1600,...}],...}
```

Options:

- **(a)** Keep DSF's behaviour and file an RRF issue to link from its `rrf-differences.md` bullet.
- **(b)** Keep DSF's behaviour without an RRF issue.
- **(c)** Follow RRF: set each axis as it is read.

Recommended: (a). Assumed meanwhile: (b). (a) is a documentation change. (c) would be a small change but goes against the rule that a refused code leaves the model and the machine consistent, and is not worth making.
