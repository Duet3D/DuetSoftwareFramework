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

DSF sets the machine positions of the axes the code names and of the axes the named letters map onto, reading a named axis from its own coordinate as a `G1` does, and homes those axes ([ToolTransform.AxesPositionedBy](../../src/DuetControlServer/Motion/ToolTransform.cs#L203), [MoveInterpreter.SetPosition](../../src/DuetControlServer/Motion/MoveInterpreter.cs#L920-L948), [GCodeHandler.cs#L651](../../src/DuetControlServer/Codes/Handlers/GCodeHandler.cs#L651)). Without a mapping tool this is RRF's behaviour. [G92Tests.G92LeavesTheAxesOfAToolsMapAloneWhenItDoesNotNameThem](../../src/SystemTests/Scenarios/Codes/Motion/G92Tests.cs#L818), [G92Tests.G92SetsAnAxisAToolMapsXOntoByItsOwnLetter](../../src/SystemTests/Scenarios/Codes/Motion/G92Tests.cs#L787) and [G92Tests.G92HomesTheAxisAToolMapsXOnto](../../src/SystemTests/Scenarios/Codes/Motion/G92Tests.cs#L764) pin it, and `rrf-differences.md` lists it under this question's number.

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

## 36. Where G30 S-1, S-2 and S-3 lift to when the Z datum is wrong

Decision 35 makes `G30 S-1`, `S-2` and `S-3` lift after every tap as a plain `G30` does, to the probe's dive height above Z0 ([GCodeHandler.Probing.cs#L519](../../src/DuetControlServer/Codes/Handlers/GCodeHandler.Probing.cs#L519), [ProbeTaps.StartingHeight](../../src/DuetControlServer/Motion/ProbeTaps.cs#L148), RRF's [ZProbe::GetStartingHeight](https://github.com/Duet3D/RepRapFirmware/blob/25ec27aec3420b730b2f558aa0564a40247503d2/src/Endstops/ZProbe.cpp#L222-L226) as [probingAtPoint4a](https://github.com/Duet3D/RepRapFirmware/blob/25ec27aec3420b730b2f558aa0564a40247503d2/src/GCodes/GCodes4.cpp#L1489) uses it). A plain `G30` has just made the stop the trigger height, so its lift always goes up by the dive height. The S values leave the datum alone, so the lift is measured from a Z0 that may be wrong. If the probe stops more than the dive height above Z0, the "lift" moves the head down, into the bed. `G30 S-1` is often run to find out how far the bed is from where Z says it is, which is when the datum is most likely to be wrong. RRF's `G30 P` and `G29` points lift the same way, but they are run once Z has been set by probing. [G30Tests.TheSParametersTapAndLiftAsAPlainG30Does](../../src/SystemTests/Scenarios/Codes/Probes/G30Tests.cs#L967) only covers a datum that is right.

The emulation bench shows it (`scripts/emulate.py run g30-s1-wrong-datum.yaml`): the datum is 15 mm out, so the probe stops at Z15 with the bed at Z14.

```yaml
name: g30 s-1 lift with a wrong datum
stacks: [rrf, dsf]
boards:
  1: EXP3HC
config: |
  M584 X1.0 Y1.1 Z1.2
  M92 X80 Y80 Z400
  M208 X-100:100 Y-100:100 Z-50:50
  M558 K0 P8 C"1.io2.in" H5 F600 T1200 A1
  G31 K0 P500 X0 Y0 Z1
steps:
  - code: G90
  - code: G92 X0 Y0 Z30
  - note: the datum is 15 mm out, so the probe triggers at Z15, well above the dive height
  - drive: { board: 1, port: io2.in, level: high, afterSteps: { driver: 2, steps: 6000 } }
  - code: G30 S-1
    timeout: 30s
  - code: M400
  - drive: { board: 1, port: io2.in, level: low }
  - code: echo move.axes[2].machinePosition
```

RRF leaves the head at Z15. DSF moves it 3600 steps (9 mm) down to Z6, 8 mm into the bed:

```
    2.238000 > G30 S-1
    2.257000 CAN 0->1 MovementLinearShaped {...,"PerDrive":[{"Steps":0,"Extrusion":0},{"Steps":0,"Extrusion":0},{"Steps":-33600,"Extrusion":"NaN"},...],...}
    3.830000 CAN 0->1 StopMovement {"WhichDrives":4}
    3.919000 CAN 0->1 MovementLinearShaped {...,"PerDrive":[{"Steps":0,"Extrusion":0},{"Steps":0,"Extrusion":0},{"Steps":-3600,"Extrusion":"NaN"},...],...}
    4.518000 < Stopped at height 15.000 mm
    4.618000 > echo move.axes[2].machinePosition
    4.618000 < 6
```

Options:

- **(a)** Measure the lift of `G30 S-1`, `S-2` and `S-3` from where the probe stopped: the head rises by the dive height (the second dive height between taps, when it is the lower), the distance a plain `G30` rises. After a tap that did not trigger, it lifts to the dive height above Z0 as now, which is up from the end of the dive.
- **(b)** Never move down: lift to the dive height above Z0, or stay where the probe stopped if that is higher. With a datum that far out, the head stays on the bed, and a second tap finds the probe already triggered.
- **(c)** Keep the lift to the dive height above Z0, as RRF's `G30 P` and `G29` lift.

Recommended: (a), the same physical motion as a plain `G30` whatever the datum. Assumed meanwhile: (a), not implemented yet: the branch still does (c). (a) is a small change to the lift in `ProbeAtPointAsync` for the points that do not set the datum and are not `G30 P` or `G29` points, plus a scenario with a wrong datum, and is not fragile. (b) is as small but leaves the case that (a) handles failing in a second way. (c) needs no change.
