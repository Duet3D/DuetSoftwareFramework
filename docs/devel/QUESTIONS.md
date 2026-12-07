# Questions for the maintainer

Decisions about the code's implementation, its tests or its behaviour that are waiting for the maintainer, recorded by agents as they come up and numbered after the last one (here and in [DECISIONS.md](DECISIONS.md)). Each gives its context, the options as a lettered list, the answer assumed meanwhile by its letter, and how difficult it is to implement and how fragile the result would be. Answered questions move to [DECISIONS.md](DECISIONS.md). The rules are in [AGENT_WORKFLOW.md](AGENT_WORKFLOW.md#questions-to-the-maintainer).

## 5. A board that refuses a spindle's output write

`M3`, `M4`, `M5`, `M568` and tool changes drive a spindle through `SpindleManager.DriveAsync`, which records the new `spindles[n].state` and `.current` and then writes the spindle's outputs one at a time, direction first. When a board refuses a write, the rest are not sent and the code fails with the board's error, but the model still shows the state and speed that were asked for. After a refused `M3 S5000` the model says the spindle turns forward at 5000 while it is stopped; after a refused `M4 S8000` on a spindle turning forward at 5000, the direction output may already be reversed with the old speed still applied, while the model says reverse at 8000. This breaks the rule that a code refused part-way leaves the model consistent with the boards. `M3M4M5Tests.ABoardRefusingASpindleWriteFailsTheCode` checks the reply and the writes, not the model. RRF has no equivalent, because its spindles drive only main board outputs.

Options:

- **(a)** Keep it as it is: the model shows what was asked for.
- **(b)** Record the new state and speed only once every write succeeded, and put the previous ones back on a refusal.
- **(c)** On a refusal, stop the spindle: record it as stopped and send the stop writes to whatever outputs accept them, then fail the code with the board's error.

Recommended: (c), because after a part-way failure the outputs are in an unknown mix, and stopped is the only state DSF can both record and try to make true. Assumed meanwhile: (a), left open by the maintainer, with a `TODO` in `SpindleManager.DriveAsync`. (b) and (c) are each a small change to `DriveAsync`, which every spindle code shares. (b) is fragile, since the outputs written before the refusal stay changed and the restored model can be wrong. (c) is not fragile, apart from a board that refuses the stop writes too, where the model says stopped without DSF knowing it.

## 16. `G30 P` with a height and no S, or an S below −1, deploys the probe in RRF

`G30 P<n> X Y Z<height>` records the height for the point without probing. RRF's `ExecuteG30` returns at once only when S is −1 or more ([GCodes6.cpp#L77-L85](https://github.com/Duet3D/RepRapFirmware/blob/25ec27aec3420b730b2f558aa0564a40247503d2/src/GCodes/GCodes6.cpp#L77-L85)). With no S, or S below −1, it falls through to `DeployZProbe` with the state left at normal ([GCodes6.cpp#L115-L119](https://github.com/Duet3D/RepRapFirmware/blob/25ec27aec3420b730b2f558aa0564a40247503d2/src/GCodes/GCodes6.cpp#L115-L119)), so `deployprobe.g` runs and nothing ever runs `retractprobe.g`. It looks like a missing `return` rather than a choice. DSF returns before the deploy whatever S is ([GCodeHandler.Probing.cs#L101-L105](../../src/DuetControlServer/Codes/Handlers/GCodeHandler.Probing.cs#L101-L105)), so it neither deploys nor retracts. [G30Tests.G30PWithAHeightRunsNoProbeMacro](../../src/SystemTests/Scenarios/Codes/Probes/G30Tests.cs#L1314) pins that, and `rrf-differences.md` lists it under this question's number.

The emulation bench reproduces it (`scripts/emulate.py run g30-p-height-deploy.yaml`):

```yaml
name: g30-p-height-deploy
boards:
  1: EXP3HC
config: |
  M584 X1.0 Y1.1 Z1.2
  M92 X80 Y80 Z400
  M208 X0:200 Y0:200 Z-50:20
  M558 K0 P8 C"1.io2.in" H5 F600 T1200
  G31 K0 P500 X0 Y0 Z0.7
  global deployRan = 0
  global retractRan = 0
files:
  sys/deployprobe.g: |
    set global.deployRan = global.deployRan + 1
  sys/retractprobe.g: |
    set global.retractRan = global.retractRan + 1
steps:
  - code: G92 X0 Y0 Z10
  - note: S-1, which returns before deploying
  - code: G30 P0 X10 Y20 Z0.3 S-1
  - code: echo global.deployRan, global.retractRan
  - note: no S
  - code: G30 P0 X10 Y20 Z0.3
  - code: echo global.deployRan, global.retractRan
  - note: S-3
  - code: G30 P1 X30 Y40 Z-0.2 S-3
  - code: echo global.deployRan, global.retractRan
  - code: M400
  - code: echo global.deployRan, global.retractRan
```

RRF deploys the probe once for each code without S or with S-3, and never retracts it, even after `M400`:

```
    3.160000 > G30 P0 X10 Y20 Z0.3 S-1
    3.200000 < G32 bed probe heights: 0.300, mean 0.300, deviation from mean 0.000
    3.320000 < 0 0
    3.400000 > G30 P0 X10 Y20 Z0.3
    3.440000 < (empty)
    3.540000 OM global.deployRan: 0 -> 1
    3.620000 < 1 0
    3.700000 > G30 P1 X30 Y40 Z-0.2 S-3
    3.740000 < (empty)
    3.840000 OM global.deployRan: 1 -> 2
    3.920000 < 2 0
    4.000000 > M400
    4.160000 < 2 0
```

DSF runs neither macro, and every `echo` replies `0 0`.

Options:

- **(a)** Keep DSF's behaviour and file an RRF issue to link from its `rrf-differences.md` bullet.
- **(b)** Keep DSF's behaviour without an RRF issue.
- **(c)** Follow RRF: deploy the probe and leave it deployed.

Recommended: (a). Assumed meanwhile: (b). (a) is a documentation change. (c) is a one-line change to `HandleProbeAsync` and not fragile, but it leaves a deployed probe that the next travel can drag across the bed.
