# Decisions

Decisions the maintainer has made, numbered in the order they were made. Each records the context, the options as a lettered list, the decision by its letter, and how difficult it is to implement and how fragile the result is. Questions still waiting for an answer are in [QUESTIONS.md](QUESTIONS.md); how they get here is in [AGENT_WORKFLOW.md](AGENT_WORKFLOW.md#questions-to-the-maintainer).

## 1. RRF references that record `move.motionSystems[].userPosition` are marked known-bad

[RepRapFirmware#1352](https://github.com/Duet3D/RepRapFirmware/issues/1352): RRF reports `move.motionSystems[].userPosition` from `raw.coords`, the head position in machine coordinates, where it should match `move.axes[].userPosition`. The regression references `g53-machine-coordinates`, `g68-rotate-coordinates` and `g29-probe-on-mapped-tool-carriage` record RRF's value, which DSF is to correct (`G92Tests.TheMotionSystemUserPositionIsTheAxesUserPosition`).

Options:

- **(a)** Mark the cases `known_bad` now.
- **(b)** Mark them once DSF reports the field.
- **(c)** Leave them until RRF's fix is re-recorded.

Decision: (a), they are marked `known_bad` with `kind: bug` and a link to #1352 now. A small edit to three cases, not fragile, but to be undone when RRF's fix is re-recorded.

## 2. `G92` keeps ignoring the workplace offset, as RRF does

[RepRapFirmware#1353](https://github.com/Duet3D/RepRapFirmware/issues/1353): RRF's `G92` ignores the workplace offset, unlike the wiki and NIST RS274NGC (after `G10 L2 P1 X20`, `G92 X50` makes the machine position 50 and the user position 30).

Options:

- **(a)** Keep RRF's behaviour until the issue is answered.
- **(b)** Change the scenarios now to expect the workplace offset to be applied, as a KnownGap.

Decision: (a), DSF keeps RRF's behaviour. `G92Tests.G92IgnoresTheWorkplaceOrigin` pins it and links the issue, and `WIKI_INACCURACIES.md` keeps its entry. Following RRF's fix later is a small change to DSF's `G92` handler and one scenario; the fragile part is the exception that system macros need to keep setting the machine position.

## 3. `G92` in a system macro

With `G92` applying the workplace offset, homing files that use it to set the machine position would need an exception.

Options:

- **(a)** `G92` sets machine coordinates in a system macro.
- **(b)** As (a), and also after `G53`.
- **(c)** No exception: `G92` applies the workplace offset everywhere.
- **(d)** Decide when RRF answers #1353.

Decision: (d), as no exception is needed while `G92` keeps RRF's behaviour (decision 2).

## 4. A board that refuses a new port for an existing `M308` sensor deletes the sensor

`M308 S<n> P"<b>.<newport>"` on a sensor that already exists asks its board to move the sensor to the new port. Duet3Expansion's `IoPort::Allocate` (`src/Duet3Expansion/src/Hardware/IoPorts.cpp`) releases the old port before it looks up the new one, so when it refuses the new port the board's sensor is left with no port, while `sensors.analog[n].port` still names the old one.

Options:

- **(a)** Keep it as it is: the model keeps the old port and the board has none.
- **(b)** Fix `IoPort::Allocate` to claim the new port before it releases the old one, so a refusal leaves the board's sensor on its old port.
- **(c)** On a refusal, DSF sends the sensor's old configuration back to the board.
- **(d)** On a refusal, DSF deletes the sensor on the board and in the model.

Decision: (d). After the board's refusal DSF sends the board `M308 S<n> P"nil"` and removes `sensors.analog[n]`, as it does for a sensor whose creation is refused; `M308Tests.M308DeletesTheSensorWhenItsBoardRefusesANewPort` pins it. RepRapFirmware keeps the sensor, which still reads the old port it has released, on the main board as on an expansion board; the emulation bench reproduces it, and [RepRapFirmware#1359](https://github.com/Duet3D/RepRapFirmware/issues/1359) asks RepRapFirmware to delete the sensor too. `rrf-differences.md` lists the difference. A small change to the M308 amendment path in DSF, reusing the release a refused creation already sends, and not fragile; a user who mistypes the port has to configure the sensor again.

## 6. `M574 P"nil"` is refused

RRF's [SwitchEndstop::Configure](https://github.com/Duet3D/RepRapFirmware/blob/25ec27aec3420b730b2f558aa0564a40247503d2/src/Endstops/SwitchEndstop.cpp#L96-L105) hands each port name to `IoPort::AssignPort`, whose [IoPort::Allocate](https://github.com/Duet3D/RepRapFirmware/blob/25ec27aec3420b730b2f558aa0564a40247503d2/src/Hardware/IoPorts.cpp#L258) takes `nil` as no pin, so `M574 X1 S1 P"nil"` creates a switch endstop with one port that never triggers, and a homing move runs its full length. For `P"<board>.nil"` the expansion board takes `nil` as no pin too and refuses with "Failed to activate input monitor on pin 255". Everywhere else in RRF and DSF, `nil` deletes (`M950 C"nil"`, `M308 P"nil"`), and the wiki documents only `M574 X0` for deleting an endstop. DSF refused `nil` as a port on board 0.

Options:

- **(a)** Follow RRF: `P"nil"` makes a switch endstop with no pin that never triggers.
- **(b)** Keep DSF's refusal, as a port that does not name an expansion board.
- **(c)** Treat `P"nil"` as `M574 X0`: delete the axis' endstop and free its pins.
- **(d)** Refuse `P"nil"`: RRF's behaviour is a bug, and a switch endstop needs a pin.

Decision: (d). The first answer was (c); the maintainer changed it to (d). `P"nil"`, `P"<board>.nil"` and `nil` as one of an axis' switches are refused with RRF's own wording for a switch endstop with no pin, "Pin name needed for switch-type endstop on X axis" ([EndstopsManager::HandleM574](https://github.com/Duet3D/RepRapFirmware/blob/25ec27aec3420b730b2f558aa0564a40247503d2/src/Endstops/EndstopsManager.cpp#L564-L569)), before anything is changed or sent. Recorded in `rrf-differences.md` and pinned by `M574Tests.NilPortIsRefused`; [RepRapFirmware#1360](https://github.com/Duet3D/RepRapFirmware/issues/1360) asks RRF to refuse it too. A small change to the port check in the `M574` handler, and not fragile. `scripts/emulate.py run m574-nil-port.yaml --stack rrf`:

```yaml
name: m574 nil port
stacks: [rrf]
boards:
  1: EXP3HC
config: |
  M564 H0 S0
  M584 X1.0 Y1.1
  M92 X80 Y80
steps:
  - code: M574 X1 S1 P"nil"
  - code: echo sensors.endstops[0]
  - code: M574
  - code: M119
  - note: a homing move runs its full length
  - code: G91
  - code: G1 H1 X-100 F6000
    timeout: 20s
  - code: M400
  - code: echo move.axes[0].machinePosition
  - note: the expansion board refuses nil as a pin name
  - code: M574 Y1 S1 P"1.nil"
  - code: echo sensors.endstops[1]
```

```text
2.980000 > M574 X1 S1 P"nil"
3.020000 < (empty)
3.060000 OM sensors.endstops[0]: null -> {"triggered":false}
3.220000 > M574
3.260000 < Endstop configuration:
X: low end switch connected to pin nil
Y: none
Z: none
3.340000 > M119
3.380000 < Endstops - X: not stopped, Y: no endstop, Z: no endstop, Z probe: at min stop
3.600000 > G1 H1 X-100 F6000
3.600000 CAN 0->1 MovementLinearShaped {...,"PerDrive":[{"Steps":-8000,"Extrusion":"NaN"}],...}
5.080000 < -100.000
5.160000 > M574 Y1 S1 P"1.nil"
5.160000 CAN 0->1 CreateInputMonitorV1 {"Handle":{"All":4160,"Minor":0,"Major":1,"Type":1},"Threshold":0,"MinInterval":30,"PinNameString":"nil",...}
5.162225 CAN 1->0 StandardReply (response) {"TextString":"Failed to activate input monitor on pin 255","ResultCode":"Error",...}
5.200000 < error: M574: Failed to activate input monitor on pin 255
5.320000 < null
```

## 9. Driver codes refused part way in rrf-differences.md

rrf-differences.md section 6.1 said "`M92`, `M350` and `M584` refused part way send the boards what they applied before the refusal. RepRapFirmware keeps it in its own settings and tells no board." For `M584`, RepRapFirmware also sends what it applied: `DoDriveMapping` records a refused `P` and still sends the steps per mm of every drive it mapped. `M906` sends each drive as it reads it, so it matches too. `M913` and `M917` had not been checked.

Options:

- **(a)** Drop `M584` from the bullet, leaving `M92` and `M350`.
- **(b)** Keep the bullet as it is.
- **(c)** Drop `M584`, and add `M913` and `M917` if the emulation bench shows RepRapFirmware tells no board for them.

Decision: (c). The emulation bench shows RepRapFirmware sending X's new value for `M913`, `M917` and `M906` before refusing Y, as `Move::SetMotorCurrent` sends each axis as it is read, and sending nothing for `M92` and `M350`. So the bullet names `M92` and `M350` only, and `M913Tests.M913RefusedPartWayKeepsAndSendsWhatItApplied` and `M917Tests.M917RefusedPartWayKeepsAndSendsWhatItApplied` pin the matching behaviour. A documentation change and two scenarios, not fragile. `scripts/emulate.py run driver-codes-refused-part-way.yaml --stack rrf`:

```yaml
name: driver codes refused part way
stacks: [rrf]
boards:
  1: EXP3HC
config: |
  M584 X1.0 Y1.1
  M92 X80 Y80
  M906 X400 Y400
steps:
  - code: M913 X50 Y-5
  - code: echo move.axes[0].percentCurrent
  - code: M917 X40 Y-5
  - code: echo move.axes[0].percentStstCurrent
  - code: M906 X600 Y-5
  - code: echo move.axes[0].current
  - code: M92 X200 Y0
  - code: echo move.axes[0].stepsPerMm
  - code: M350 X32 Y-1
  - code: echo move.axes[0].microstepping.value
```

```text
2.980000 > M913 X50 Y-5
2.980000 CAN 0->1 SetMotorCurrents {"DriversToUpdate":1,"Values":[200],"RequestId":4,"Zero":0}
3.020000 < error: at column 11: M913: value must be not less than zero
3.220000 > M917 X40 Y-5
3.220000 CAN 0->1 SetStandstillCurrentFactor {"DriversToUpdate":1,"Values":[40],"RequestId":5,"Zero":0}
3.260000 < error: at column 11: M917: value must be not less than zero
3.460000 > M906 X600 Y-5
3.460000 CAN 0->1 SetMotorCurrents {"DriversToUpdate":1,"Values":[300],"RequestId":6,"Zero":0}
3.500000 < error: at column 12: M906: value must be not less than zero
3.700000 > M92 X200 Y0
3.740000 < error: at column 11: M92: value must be greater than zero
3.840000 > echo move.axes[0].stepsPerMm
3.880000 < 200.00
3.960000 > M350 X32 Y-1
4.000000 < error: at column 11: M350: expected number after 'Y'
4.100000 > echo move.axes[0].microstepping.value
4.140000 < 32
```

## 14. Asking a switch's board for its state before a homing move

RepRapFirmware's `SwitchEndstop::PrimeAxis` asks each remote switch's board to watch it before every homing move (a `ChangeInputMonitorV1` with action 1 and parameter 0, seen on the emulation bench), takes the switch's state from the reply and fails the move if the board refuses, which is how it notices a board that reset and lost its monitors. DSF uses the state the boards report as it changes and asks no board.

Options:

- **(a)** Keep the difference, and re-create a reset board's monitors when it reconnects.
- **(b)** Port `PrimeAxis` for switches.

Decision: (a), changed from (b) before anything was ported. `ScheduleMoveEndstopTests.NoBoardIsAskedBeforeAHomingMove` pins it and rrf-differences.md section 2.3 lists it; `M119` asks no board in either stack, so it is not part of the difference. Nothing to implement and not fragile, but a board that resets goes unnoticed until reconnecting boards are reconfigured (KNOWN_BUGS.md, Expansion boards that reset).

## 15. The severity of a code DSF does not support

`WRITING_SYSTEM_TESTS.md` said a scenario asserts `Reply.IsError(CodeErrors.NotSupported)` for an unsupported code. A code with no handler, such as `M914`, `M954`, `M576` and `M670`, replies with a warning, as RepRapFirmware's `warningNotSupported` does, while a form a handler or a board declines, such as `M569.3` and `M569.8`, is an error, as in RepRapFirmware.

Options:

- **(a)** A code with no handler is a warning, as in RepRapFirmware; correct `WRITING_SYSTEM_TESTS.md`.
- **(b)** Every unsupported code is an error; change the fallback and the scenarios that assert a warning.

Decision: (a). `WRITING_SYSTEM_TESTS.md` says a code with no handler asserts `Reply.IsWarning(CodeErrors.NotSupported)` and a declined form `Reply.IsError(CodeErrors.NotSupported)`, which the scenarios already do. A documentation change, not fragile.

## 20. Negative values: an extruder's refused, an axis' raised to the minimum

[rrf-differences.md section 3.1](../../src/Documentation/articles/rrf-differences.md) has DSF refuse a negative extruder value in `M92`, `M201`, `M203`, `M205`, `M350`, `M566`, `M906`, `M913` and `M917`. For `M201`, `M203`, `M205`, `M566`, `M913` and `M917` RepRapFirmware raises a negative axis value and a negative extruder value alike to the minimum (for example [Move::SetInstantDv](https://github.com/Duet3D/RepRapFirmware/blob/25ec27aec3420b730b2f558aa0564a40247503d2/src/Movement/Move2.cpp#L182-L184)), and DSF still raises a negative axis value ([MCodeHandler.Motion.cs:174](../../src/DuetControlServer/Codes/Handlers/MCodeHandler.Motion.cs#L174)) while refusing an extruder's ([MCodeHandler.Motion.cs:188](../../src/DuetControlServer/Codes/Handlers/MCodeHandler.Motion.cs#L188)), as [M201Tests.M201RefusesANegativeExtruderValue](../../src/SystemTests/Scenarios/Codes/Motion/M201Tests.cs#L85) asserts. So one code treats the two differently where RepRapFirmware does not. On the emulation bench RepRapFirmware gives an extruder 0.01 steps/mm for `M92 E-100`, 0.1 for `M201 E-100`, 30 for `M203 E-100`, 6.0 for `M566 E-60`, and 0 % for `M913 E-10` and `M917 E-10`; it stores `M906 E-100` as -100 mA, and `M350 E-1:64` skips extruder 0 and sets extruder 1 with no error.

Options:

- **(a)** Refuse a negative value for an axis too, in every code that refuses one for an extruder.
- **(b)** Raise a negative extruder value to the minimum, as RepRapFirmware does, and refuse only where RepRapFirmware stores a negative value (`M906`) or skips it silently (`M350`).
- **(c)** Keep it as it is.

Decision: (a). A negative axis value is refused wherever a negative extruder value is, in `M201`, `M203`, `M205`, `M566`, `M913` and `M917`. A one-line reader change in each handler's axis branch, not fragile.

## 21. Endstop switch input monitors use RRF's 30 ms minimum report interval, not 0

RRF creates a switch endstop's input monitor with [`SwitchEndstop::MinimumSwitchReportInterval`](https://github.com/Duet3D/RepRapFirmware/blob/25ec27aec3420b730b2f558aa0564a40247503d2/src/Endstops/SwitchEndstop.h#L52), 30 ms (`m574-endstop-switch-low` records `minInterval` 30). DSF sent 0, on the argument that it stops the move at the first edge and accepts the chatter. The interval does not delay the first edge, and the board timestamps the edge in its interrupt, so once the position at the trigger timestamp is used the revert lands on that edge whatever the interval.

Options:

- **(a)** Keep 0: every change is reported, with no bound on how often a bouncing switch reports.
- **(b)** Match RRF: 30 ms.

Decision: (b). [`EndstopMinReportInterval`](../../src/DuetControlServer/Codes/Handlers/MCodeHandler.Motion.cs#L81) is 30, pinned by `M574Tests.SwitchEndstopAsksTheBoardCarryingItsPinToWatchIt`. A one-line change, and not fragile. Answered as question 7. A change held back by the interval and reaching the controller more than 10 ms late has its time replaced by the controller's present, so the travel during the hold is not wound back ([endstops.md §3](../../src/Documentation/articles/endstops.md)).

## 22. The SPI protocol version stays at 8 for the header's master clock

The SPI transfer header's `masterClock` carries the controller's step clock when the previous full transfer completed, read in DuetCANMaster's SPI interrupt, rather than when the controller armed the transfer. DuetRealtimeCore pairs it with its own timestamp of that previous transfer, and takes no sample across an outage. The wire layout is unchanged. [`MessageFormats.h`](../../lib/DuetSpiInterface/include/DuetSpiProtocol/MessageFormats.h) says `ProtocolVersion` is incremented whenever the protocol details change, but recent changes to what a field means (a CAN request answered with one result code, an endstop watch the controller could not record) left it at 8.

Options:

- **(a)** Leave `ProtocolVersion` at 8, as for the recent changes to field meanings.
- **(b)** Bump it to 9 on both sides (`MessageFormats.h`, the C# and scripted-controller copies), so that a mismatched pair refuses to connect and asks for the firmware to be updated.

Decision: (a). Answered as question 8. A mismatched pair still connects:

- An older DuetControlServer with this DuetCANMaster keeps rejecting the step-clock fit.
- This DuetControlServer with an older DuetCANMaster still synchronises, because the older firmware reads the clock as it arms the next transfer, just after the previous one completed.
- `MotionStopped.whenTriggered` is now always a time, so this DuetControlServer no longer locates a stop at its own present when it is 0. An older DuetCANMaster still sends 0 for a `CanMessageInputChangedV1` board and for an input already active when the move arrives, and those stops are then wound back to a meaningless position.

Leaving it is trivial and changes nothing; the cost is the silent degradation above for anyone updating one side only.

## 23. M111 F, the size of a debug buffer DSF does not have

RRF's `M111 F` sets the size of the ISR debug buffer and refuses a size that is not a power of 2 with "F must be a power of 2" ([RepRap.cpp:1114](https://github.com/Duet3D/RepRapFirmware/blob/25ec27aec3420b730b2f558aa0564a40247503d2/src/Platform/RepRap.cpp#L1114), [Platform::SetDebugBufferSize](https://github.com/Duet3D/RepRapFirmware/blob/25ec27aec3420b730b2f558aa0564a40247503d2/src/Platform/Platform.cpp#L397)). F also counts as a parameter seen, so `M111 F256` with no P clears every module and reports. DSF writes its debug lines to its log and the native engine's through the link's event ring, so there is no buffer for F to size. [MCodeHandler.cs:1360](../../src/DuetControlServer/Codes/Handlers/MCodeHandler.cs#L1360) does not read F, which [M111Tests.FIsIgnored](../../src/SystemTests/Scenarios/Codes/General/M111Tests.cs) asserts.

Options:

- **(a)** Check F as RRF does, refusing a size that is not a power of 2, and otherwise ignore it apart from counting it as seen.
- **(b)** Refuse F as not supported.
- **(c)** Accept any F silently, counting it as seen.
- **(d)** Ignore F entirely: neither check it nor count it as seen.

Decision: (d). `M111 F` behaves as `M111` without F. Removing the check is trivial and not fragile.

## 24. M111 P17 and accelerometer and closed loop data

RRF prints every buffer it receives under `M111 P17`, as raw bytes, accelerometer and closed loop data included ([CanInterface.cpp:1053](https://github.com/Duet3D/RepRapFirmware/blob/25ec27aec3420b730b2f558aa0564a40247503d2/src/CAN/CanInterface.cpp#L1053)). DSF logs each unsolicited message on the link's event thread ([LinkService.cs:770](../../src/DuetControlServer/Link/LinkService.cs#L770)), before routing it, and decodes it to JSON. An `M956` capture or an `M569.5` collection sends hundreds of 64-byte frames a second. Decoding each one and writing it to the console logger, whose queue blocks the writer once it is full, can delay the replies queued behind them on the same thread until requests time out. The samples are already in the CSV file the capture or collection writes. [CanDebug.Payload](../../src/DuetControlServer/Link/CanDebug.cs#L79) shows `AccelerometerData` and `ClosedLoopData` by their length only, which [CanDebugTests.BulkDataIsShownByItsLength](../../src/UnitTests/Link/CanDebugTests.cs) asserts. The effect on a real capture has not been measured.

Options:

- **(a)** Show accelerometer and closed loop data by their length only.
- **(b)** Decode them like every other message, as RRF prints them all.
- **(c)** Decode them, but log only one in so many while a capture runs, saying how many were left out.

Decision: (a). Accelerometer and closed loop data are logged as `<type>: <n> bytes`, because the decoded samples add nothing the CSV file does not hold and the cost would fall on the thread that completes every CAN request. It is a few lines in `CanDebug.Payload` and not fragile; a type added later that arrives as fast has to be added to the list there.

## 25. CAN traffic at the Debug log level

Before `M111 P17` logged CAN traffic, DuetControlServer wrote a line for each request it queued and each reply fragment it received at the Debug log level, and for each unsolicited message at Trace, whatever M111 had set. `M111 P17` replaces those lines ([LinkInterface.cs:346](../../src/DuetControlServer/Link/LinkInterface.cs#L346), [LinkService.cs:748](../../src/DuetControlServer/Link/LinkService.cs#L748), [LinkService.cs:770](../../src/DuetControlServer/Link/LinkService.cs#L770)), so with the flags cleared, as they are at start-up, no CAN traffic is logged at any level. Traffic before `M111 P17 S1` runs cannot be seen, so the line has to go at the start of `config.g` to show what `config.g` sends, and anything exchanged before `config.g` runs is never shown. RRF has only the M111 output.

Options:

- **(a)** Log CAN traffic only under `M111 P17`.
- **(b)** Also write the old one-line summaries at Debug when the CAN flags are cleared.
- **(c)** Write the full decoded lines at Debug when the CAN flags are cleared, and at Information when they are set.

Decision: (a). CAN traffic is logged only while a CAN flag is set, as the [debug logging article](../../src/Documentation/articles/debug-logging.md#can-p17) describes. Nothing to implement and not fragile.

## 29. RRF's G92 with a tool that maps an axis letter

RRF's `G92` writes the user positions it is given and then runs every axis back through `ToolOffsetTransform` with no axis named explicitly ([GCodes3.cpp#L116](https://github.com/Duet3D/RepRapFirmware/blob/25ec27aec3420b730b2f558aa0564a40247503d2/src/GCodes/GCodes3.cpp#L116), [ToolOffsetTransform](https://github.com/Duet3D/RepRapFirmware/blob/25ec27aec3420b730b2f558aa0564a40247503d2/src/GCodes/GCodes.cpp#L4994-L5029)), then sets every motor from the result ([MovementState::SetNewPositionOfOwnedAxes](https://github.com/Duet3D/RepRapFirmware/blob/25ec27aec3420b730b2f558aa0564a40247503d2/src/Movement/RawMove.cpp#L439-L457)). It marks as homed the axes the code names ([GCodes3.cpp#L127](https://github.com/Duet3D/RepRapFirmware/blob/25ec27aec3420b730b2f558aa0564a40247503d2/src/GCodes/GCodes3.cpp#L127)). With no tool, or a tool that maps each letter to its own axis, that is the same as setting the named axes. With a tool that maps a letter onto other axes it is not:

- With a duplication tool (`M563 P0 X0:3`) and the two carriages apart, a `G92` naming any axis gives both carriages the tool's X, which is the mean of the two, without moving either. Every later move is off by the difference on both carriages.
- With a tool that maps X onto U alone, `G92 U20` changes U's reported user position and leaves its motor where it was, because the transform takes U's coordinate from X. The next `G1 U…` is measured from the old position. `G1 U…` itself reads U's own coordinate, because `DoStraightMove` passes the axes it names as explicit ([GCodes.cpp#L2633](https://github.com/Duet3D/RepRapFirmware/blob/25ec27aec3420b730b2f558aa0564a40247503d2/src/GCodes/GCodes.cpp#L2633)).
- With the same tool, `G92 X60` sets U and marks X homed. X's motor position did not change and U's, which it did set, is not marked homed.

DSF sets the machine positions of the axes the code names and of the axes the named letters map onto, and homes those axes ([ToolTransform.AxesPositionedBy](../../src/DuetControlServer/Motion/ToolTransform.cs#L204), [MoveInterpreter.SetPosition](../../src/DuetControlServer/Motion/MoveInterpreter.cs#L931), [GCodeHandler.cs#L666](../../src/DuetControlServer/Codes/Handlers/GCodeHandler.cs#L666)). Without a mapping tool this is RRF's behaviour. [G92Tests.G92LeavesTheAxesOfAToolsMapAloneWhenItDoesNotNameThem](../../src/SystemTests/Scenarios/Codes/Motion/G92Tests.cs#L822), [G92Tests.G92HomesTheAxisAToolMapsXOnto](../../src/SystemTests/Scenarios/Codes/Motion/G92Tests.cs#L744) and [G92Tests.G92XHomesEveryAxisOfTheToolsXMap](../../src/SystemTests/Scenarios/Codes/Motion/G92Tests.cs#L867) pin it, and `rrf-differences.md` lists it under this decision's number.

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

Moves have the same two positions for one axis. With X mapped onto U, RRF's `G1 X40 U30` moves U to 30 and ignores X, `G2 X60 Y20 I10 J0 U30` runs the arc with U following X and jumps U back in its last segment, and `G38.3 U80` ([GCodes6.cpp#L688](https://github.com/Duet3D/RepRapFirmware/blob/25ec27aec3420b730b2f558aa0564a40247503d2/src/GCodes/GCodes6.cpp#L688)) does nothing. With `M563 P0 X0:3`, `G1 U60` from 40 moves U alone, and the next move of Y moves it again: X and U both go to 50, the point between them, if the machine stopped after `G1 U60`, and U goes back to 40 if it did not. The emulation bench shows all of these:

```yaml
name: codes naming an axis the tool maps X onto
boards:
  1: EXP3HC
config: |
  M584 X1.0 Y1.1 U1.2
  M92 X80 Y80 U80
  M208 X0:200 Y0:200 U0:200
  M558 K0 P8 C"1.io0.in" F6000 T6000 H5
  M563 P0 S"map" X3
  M563 P1 S"dup" X0:3
  G92 X10 Y0 U50
steps:
  - drive: { board: 1, port: io0.in, level: low }
  - code: T0 P0
  - code: G1 X40 U30 F6000
  - code: M400
  - code: echo move.axes[0].userPosition, move.axes[3].machinePosition
  - code: G1 X50 F6000
  - code: M400
  - code: G38.3 U80
    timeout: 20s
  - code: echo move.axes[3].machinePosition
  - code: T-1 P0
  - code: G1 X40 U40 F6000
  - code: T1 P0
  - code: G1 U60 F6000
  - code: M400
  - code: G1 Y10 F6000
  - code: M400
  - code: echo move.axes[0].machinePosition, move.axes[3].machinePosition
  - note: the same without stopping between the two moves
  - code: T-1 P0
  - code: G1 X40 U40 F6000
  - code: T1 P0
  - code: G1 U60 F6000
  - code: G1 Y20 F6000
  - code: M400
  - code: echo move.axes[0].machinePosition, move.axes[3].machinePosition
  - code: T-1 P0
  - code: T0 P0
  - code: G1 X50 Y10 F6000
  - code: G2 X60 Y20 I10 J0 U30 F6000
  - code: M400
  - code: echo move.axes[0].userPosition, move.axes[3].machinePosition
```

Options:

- **(a)** Let `G92` set an axis by its own letter whatever the tool maps onto it, as a `G1` moves it, and file an RRF issue.
- **(b)** The same without an RRF issue.
- **(c)** Follow RRF: transform every axis, and home the axes named.
- **(d)** Refuse a code that sets the user position of an axis the tool maps X, Y or Z onto, when it names that axis by its own letter.

Decision: (d). X, Y and Z are always accepted and go through the tool's map. Any other letter is refused if its axis is in the tool's X, Y or Z map.

- It applies to every code that sets a user position: `G0`, `G1`, `G2`, `G3`, `G38.2` to `G38.5` and `G92`.
- A code that names such an axis along with others is refused whole and changes nothing.
- The error says why and what to do instead: "Axis U is controlled by X while tool 0 is selected. Use X instead, or deselect the tool".
- `G1 H1` to `H4` and `G28` are not affected, because they do not go through the tool's map. Homing and parking macros use them.
- An absolute `G53` move is not affected, because it ignores the tool's map (decision 33).
- `G92` homes the axes whose machine position it set, so `G92 X` with X mapped onto U alone homes U and not X.

The refusal is one check, [ToolTransform.RefuseMappedAxesNamed](../../src/DuetControlServer/Motion/ToolTransform.cs#L295), that each of these codes makes on the axes it names before it sets anything: `G0` and `G1` in [MoveInterpreter.BuildRawMove](../../src/DuetControlServer/Motion/MoveInterpreter.cs#L146), which `G2`, `G3` and `G38.2` to `G38.5` are to go through as well, and `G92` in [GCodeHandler.cs#L634](../../src/DuetControlServer/Codes/Handlers/GCodeHandler.cs#L634). [G92Tests.G92RefusesAnAxisTheToolMapsALetterOnto](../../src/SystemTests/Scenarios/Codes/Motion/G92Tests.cs#L776), [MappedAxisLetterTests.AMoveNamingAMappedAxisIsRefused](../../src/SystemTests/Scenarios/Behaviour/Moves/MappedAxisLetterTests.cs#L48) and [MappedAxisLetterTests.ARelativeMoveNamingAMappedAxisIsRefused](../../src/SystemTests/Scenarios/Behaviour/Moves/MappedAxisLetterTests.cs#L84) pin it. DSF has no `G2`, `G3` or `G38.2` to `G38.5` yet, so [MappedAxisLetterTests.AnArcNamingAMappedAxisIsRefused](../../src/SystemTests/Scenarios/Behaviour/Moves/MappedAxisLetterTests.cs#L65) and [G38Tests.G38RefusesAnAxisTheToolMapsALetterOnto](../../src/SystemTests/Scenarios/Codes/Probes/G38Tests.cs#L57) are known gaps. The check is not fragile. It breaks macros that rely on `G1 U` while a tool maps X onto U, such as the `G1 U200` in the homez.g of Duet's IDEX guide when it runs with the second tool selected.

RRF issues: [RepRapFirmware#1384](https://github.com/Duet3D/RepRapFirmware/issues/1384) for `G92` with a mapped axis, [RepRapFirmware#1385](https://github.com/Duet3D/RepRapFirmware/issues/1385) for `G92` moving the datum of the axes it does not name, and [RepRapFirmware#1386](https://github.com/Duet3D/RepRapFirmware/issues/1386) asking for the same rule in RRF's moves.

## 30. RRF's G92 converts a rotary axis from inches under G20

RRF reads every `G92` value with `GetDistance`, which multiplies by 25.4 under `G20` whatever the axis ([GCodes3.cpp#L95](https://github.com/Duet3D/RepRapFirmware/blob/25ec27aec3420b730b2f558aa0564a40247503d2/src/GCodes/GCodes3.cpp#L95)). Its moves take a rotary axis in degrees whatever `G20` says ([GCodes.cpp#L2400-L2409](https://github.com/Duet3D/RepRapFirmware/blob/25ec27aec3420b730b2f558aa0564a40247503d2/src/GCodes/GCodes.cpp#L2400-L2409)), so `G92 A1` under `G20` makes A 25.4°, and a following `G1 A2` turns A back by 23.4°. RRF's `G10 L2` and `G10 L20` do the same with a rotary axis' origin, and DSF already takes those in degrees ([G10Tests.G10L2FollowsTheDistanceUnits](../../src/SystemTests/Scenarios/Codes/Tools/G10Tests.cs#L300)).

DSF takes a rotary axis' `G92` value in degrees ([GCodeHandler.cs#L624](../../src/DuetControlServer/Codes/Handlers/GCodeHandler.cs#L624)), pinned by [G92Tests.G92TakesARotaryAxisInDegreesUnderG20](../../src/SystemTests/Scenarios/Codes/Motion/G92Tests.cs#L221); `rrf-differences.md` lists it under this decision's number.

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

Decision: (a). RRF's conversion is a bug: `G92` takes a rotary axis' value in degrees, as DSF already does. [RepRapFirmware#1366](https://github.com/Duet3D/RepRapFirmware/issues/1366) asks RRF to do the same in `G92`, `G10 L2` and `G10 L20`, and in `M206` and `G38.2` to `G38.5`, which read their axes the same way. DSF's `M206` and `G38.2` to `G38.5` are to take a rotary axis in degrees too when they are ported, pinned meanwhile by the known gaps `M206Tests.M206FollowsTheDistanceUnits` and `G38Tests.G38TakesARotaryAxisInDegreesUnderG20`. Nothing to implement for `G92`, and not fragile.

## 31. RRF's G92 refused part-way leaves the user position changed

RRF assigns each axis' user position as it reads it ([GCodes3.cpp#L95-L97](https://github.com/Duet3D/RepRapFirmware/blob/25ec27aec3420b730b2f558aa0564a40247503d2/src/GCodes/GCodes3.cpp#L95-L97)) and reads E afterwards ([GCodes3.cpp#L105](https://github.com/Duet3D/RepRapFirmware/blob/25ec27aec3420b730b2f558aa0564a40247503d2/src/GCodes/GCodes3.cpp#L105)). If E has no value, reading it throws: the code is refused, but the axes before it already have their new user positions, and `SetNewPositionOfOwnedAxes` never runs. The reported position is then the new one while the motors are where they were, and the next move is measured from the new one.

DSF reads every value before setting any, so a refused `G92` changes nothing ([GCodeHandler.cs#L613](../../src/DuetControlServer/Codes/Handlers/GCodeHandler.cs#L613)), pinned by [G92Tests.G92RefusedForTheExtruderValueChangesNoAxis](../../src/SystemTests/Scenarios/Codes/Motion/G92Tests.cs#L246); `rrf-differences.md` lists it under this decision's number.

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

Decision: (b). DSF reads every value before setting any and no RRF issue is filed; `rrf-differences.md` lists the difference under this decision's number. Nothing further to implement and not fragile.

## 32. `G53` ignores babystepping and the Z hop of a retracted tool

RRF's `G53` adds the selected tool's offset for each named axis to the user position ([GCodes.cpp#L2433-L2436](https://github.com/Duet3D/RepRapFirmware/blob/25ec27aec3420b730b2f558aa0564a40247503d2/src/GCodes/GCodes.cpp#L2433-L2436), [MovementState::GetCurrentToolOffset](https://github.com/Duet3D/RepRapFirmware/blob/25ec27aec3420b730b2f558aa0564a40247503d2/src/Movement/RawMove.cpp#L409-L412)), so that `ToolOffsetTransform`'s subtraction of the offset cancels. The transform also adds the babystep of every axis and the Z hop of a retracted tool to its Z axes ([GCodes.cpp#L5015-L5019](https://github.com/Duet3D/RepRapFirmware/blob/25ec27aec3420b730b2f558aa0564a40247503d2/src/GCodes/GCodes.cpp#L5015-L5019)), and `G53` cancels neither, so a `G53` move ends that far from the machine position it names. The wiki says `G53` ignores "any coordinate offset of the workplace coordinate system currently in use, and also ... any tool offsets", which leaves babystepping and the Z hop open. Both are adjustments of where the machine goes that every move carries, rather than offsets of a coordinate system, so RRF's behaviour may be intended.

When the question was asked, DSF did the same.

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

Decision: (b), for every axis: a `G53` move reaches the machine position it names whatever the babystep of that axis, and whatever Z hop applies to it, which is every axis of the tool's Z map rather than Z alone. The user position is what the inverse transform makes of that machine position, so the babystep stays in force for the next ordinary move. An axis a `G53` move takes out of the hop is no longer hopped (decision 48). [G53Tests.G53IgnoresTheBabystep](../../src/SystemTests/Scenarios/Codes/Motion/G53Tests.cs#L303), [G53Tests.G53IgnoresTheZHopAndTakesItOff](../../src/SystemTests/Scenarios/Codes/Motion/G53Tests.cs#L350) and [G53Tests.G53TakesTheZHopOffOnlyTheAxesItNames](../../src/SystemTests/Scenarios/Codes/Motion/G53Tests.cs#L399) pin it, the last two as known gaps until DSF has firmware retraction, and `rrf-differences.md` lists it under this decision's number. Implemented for the babystep, and not fragile: [MoveInterpreter.BuildRawMove](../../src/DuetControlServer/Motion/MoveInterpreter.cs#L314) gives the axes the code names their machine coordinates without the tool transform, and [MoveInterpreter.SyncInterpreterToNamedAxes](../../src/DuetControlServer/Motion/MoveInterpreter.cs#L990) takes their user positions back from those. RRF issue: [RepRapFirmware#1389](https://github.com/Duet3D/RepRapFirmware/issues/1389).

## 33. `G53` ignores the selected tool's axis map

RRF's `G53` adds the selected tool's offset for the axis the code names to the user position ([GCodes.cpp#L2433-L2436](https://github.com/Duet3D/RepRapFirmware/blob/25ec27aec3420b730b2f558aa0564a40247503d2/src/GCodes/GCodes.cpp#L2433-L2436)). `ToolOffsetTransform` gives each axis of the letter's map the letter's coordinate less that axis' own offset ([GCodes.cpp#L5015-L5025](https://github.com/Duet3D/RepRapFirmware/blob/25ec27aec3420b730b2f558aa0564a40247503d2/src/GCodes/GCodes.cpp#L5015-L5025)). Where a tool maps a letter onto another axis, the two offsets differ and `G53` does not reach the machine position it names:

- With a tool that maps X onto U alone, `G53 G1 X20` sends U to 20 plus the tool's X offset less its U offset, and leaves the axis lettered X alone. An IDEX machine's second tool usually has its offset in U and none in X, so a `G53 G1 X…` in its tool change macro misses by the U offset, which is the bug this fix is about on a single-carriage machine.
- With a duplication tool (`M563 P1 X0:3`), `G53 G1 X20` sends X to 20 and U to 20 plus the X offset less the U offset.
- `G53 G1 U…` names U itself and reaches its machine position, because the code names U explicitly and its own offset is cancelled.

The wiki says `G53` ignores "any tool offsets" ([G-code dictionary](https://docs.duet3d.com/User_manual/Reference/Gcodes#g53-use-machine-coordinates)), which RRF does only where each letter drives its own axis; [WIKI_INACCURACIES.md](WIKI_INACCURACIES.md#g53-use-machine-coordinates) records it.

When the question was asked, DSF did the same. Decision 29 is the same mismatch between a letter and the axes its map drives, for `G92`.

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
- **(b)** `G53` cancels each driven axis' own offset, so every axis the letter maps onto reaches the named machine position: the tool transform is told which axes `G53` positions and leaves their tool offsets out. The user position then has no single value for a duplication tool whose carriages have different offsets, and would be the mean as `ToolOffsetInverseTransform` reports it, as in decision 29.
- **(c)** `G53` ignores the tool's map as well as its offsets, so `G53 G1 X20` moves the axis lettered X to 20, as with no tool selected.
- **(d)** As (a), and file an RRF issue asking which of (b) and (c) RRF intends.

Decision: (c). `G53` names machine axes, so `G53 G1 X20` moves the axis lettered X to machine 20 and leaves the axes the tool maps X onto where they are, whether or not the map includes X itself, as with no tool selected. The tool's map applies again to the next ordinary move. A tool change macro on an IDEX machine can then park either carriage by its own letter. [G53Tests.G53IgnoresTheToolsAxisMap](../../src/SystemTests/Scenarios/Codes/Motion/G53Tests.cs#L460) pins it for X onto U, X onto X and U, and Z onto U, and [G53Tests.G53UWithXMappedOntoUReachesTheMachinePosition](../../src/SystemTests/Scenarios/Codes/Motion/G53Tests.cs#L487) pins `G53 U`, which RRF already gets right. `rrf-differences.md` lists it under this decision's number. Implemented: [MoveInterpreter.BuildRawMove](../../src/DuetControlServer/Motion/MoveInterpreter.cs#L314) gives the axes a `G53` move names their machine coordinates without the tool transform, and the axes it does not name keep their machine position. [MoveInterpreter.SyncInterpreterToNamedAxes](../../src/DuetControlServer/Motion/MoveInterpreter.cs#L990) gives a new user position to the named axes and to any letter whose map includes one of them, as the inverse transform makes it. It is somewhat fragile, because the user position of a letter whose map leaves out the letter's own axis does not say where that axis is, so code that reads one back from the other has to take care, as decision 29 already requires of `G92`. With a duplication tool, a `G53` move that names one carriage leaves the two disagreeing about X. Its user position is then their mean, as after selecting the tool with the carriages apart, and the next ordinary move, whichever axis it names, brings both to it. RRF issue: [RepRapFirmware#1388](https://github.com/Duet3D/RepRapFirmware/issues/1388).

## 36. The heaters are resumed after a probe's board refuses to watch the probe

With `M558 B1`, RRF suspends every heater before a tap: `probingAtPoint2b` ([GCodes4.cpp#L1342](https://github.com/Duet3D/RepRapFirmware/blob/25ec27aec3420b730b2f558aa0564a40247503d2/src/GCodes/GCodes4.cpp#L1342)) for G30, `gridProbing2b` ([GCodes4.cpp#L938](https://github.com/Duet3D/RepRapFirmware/blob/25ec27aec3420b730b2f558aa0564a40247503d2/src/GCodes/GCodes4.cpp#L938)) for G29. It resumes them when the probe is already triggered ([GCodes4.cpp#L1372](https://github.com/Duet3D/RepRapFirmware/blob/25ec27aec3420b730b2f558aa0564a40247503d2/src/GCodes/GCodes4.cpp#L1372), [#L966](https://github.com/Duet3D/RepRapFirmware/blob/25ec27aec3420b730b2f558aa0564a40247503d2/src/GCodes/GCodes4.cpp#L966)) and after the probing move ([GCodes4.cpp#L1413](https://github.com/Duet3D/RepRapFirmware/blob/25ec27aec3420b730b2f558aa0564a40247503d2/src/GCodes/GCodes4.cpp#L1413), [#L1001](https://github.com/Duet3D/RepRapFirmware/blob/25ec27aec3420b730b2f558aa0564a40247503d2/src/GCodes/GCodes4.cpp#L1001)). When the board refuses `SetProbing(true)`, RRF only sets "failed to enable probe" and retracts the probe ([GCodes4.cpp#L1385-L1390](https://github.com/Duet3D/RepRapFirmware/blob/25ec27aec3420b730b2f558aa0564a40247503d2/src/GCodes/GCodes4.cpp#L1385-L1390), [#L976-L981](https://github.com/Duet3D/RepRapFirmware/blob/25ec27aec3420b730b2f558aa0564a40247503d2/src/GCodes/GCodes4.cpp#L976-L981)), so the heaters stay suspended until something else resumes them. DSF resumes the heaters however the tap ended: `ProbeAtPointAsync`, which G30 and G29 share, does it in a `finally` until the probing move starts ([GCodeHandler.Probing.cs#L475](../../src/DuetControlServer/Codes/Handlers/GCodeHandler.Probing.cs#L475)), and `DiveAsync` in its own from then on ([GCodeHandler.Probing.cs#L598](../../src/DuetControlServer/Codes/Handlers/GCodeHandler.Probing.cs#L598)).

The emulation bench reproduces it (`scripts/emulate.py run g30-refused-probe-heaters.yaml`). Resetting the probe's board with `M999 B1` makes it forget the probe's input monitor, so the board refuses the `ChangeInputMonitor` that `SetProbing(true)` sends. The heater is on another board, which is not reset:

```yaml
name: g30-refused-probe-heaters
boards:
  1: EXP3HC
  2: EXP3HC
beforeConfig:
  - thermistor: { board: 2, port: temp0, celsius: 25 }
config: |
  M584 X1.0 Y1.1 Z1.2
  M92 X80 Y80 Z400
  M208 X0:200 Y0:200 Z-50:20
  M308 S0 P"2.temp0" Y"thermistor"
  M950 H0 C"2.out0" T0
  M558 K0 P8 C"1.io2.in" H5 F600 T1200 B1
  G31 K0 P500 X0 Y0 Z0.7
steps:
  - code: G92 X0 Y0 Z10
  - note: reset the probe's board, which forgets the probe's input monitor
  - code: M999 B1
  - wait: 10s
  - note: G30 asks board 1 to watch a probe it no longer has
  - code: G30
    timeout: 30s
  - wait: 2s
  - code: echo heat.heaters[0].state
```

RRF sends `SetHeaterTemperature` command 4 (suspend) to board 2, is refused by board 1, and never sends command 5 (resume):

```
   13.460000 > G30
   13.460000 CAN 0->2 SetHeaterTemperatureV1 {"SetPoint":0,"HeaterNumber":0,"Function":0,"Command":4,...}
   13.462000 CAN 0->1 ChangeInputMonitorV1 {"Handle":{"All":12288,...},"Param":2,"Action":4,...}
   13.463000 CAN 1->0 StandardReply (response) {"TextString":"Board 1 does not have input handle 3000","ResultCode":"Error",...}
   13.500000 < error: G30: failed to enable probe
   15.660000 > echo heat.heaters[0].state
```

DSF sends the same suspend and gets the same refusal, then resumes the heater:

```
   12.131000 CAN 0->2 SetHeaterTemperatureV1 {"SetPoint":0,"HeaterNumber":0,"Function":0,"Command":4,...}
   12.146000 CAN 1->0 StandardReply (response) {"TextString":"Board 1 does not have input handle 3000","ResultCode":"Error",...}
   12.159000 CAN 0->2 SetHeaterTemperatureV1 {"SetPoint":0,"HeaterNumber":0,"Function":0,"Command":5,...}
   12.168000 < error: G30: Board 1 does not have input handle 3000
```

The suspension does not show in the object model: `heat.heaters[0].state` reads `off` on both stacks, as the heater was off.

Options:

- **(a)** Always resume the heaters, in G30 and G29 alike.
- **(b)** Follow RRF: leave the heaters suspended when the board refuses.

Decision: (a). It is listed in `rrf-differences.md` and pinned for G30 and G29 by [M558Tests.M558B1ResumesTheHeatersWhenTheBoardRefusesToWatchTheProbe](../../src/SystemTests/Scenarios/Codes/Probes/M558Tests.cs#L924). Already implemented, in the `finally` blocks of the tap both codes share, and not fragile: any way out of a tap passes through one of them, a cancelled one included ([M558Tests.M558B1ResumesTheHeatersWhenTheTapIsCancelled](../../src/SystemTests/Scenarios/Codes/Probes/M558Tests.cs#L965)). RepRapFirmware's behaviour is a bug. Reported as [RepRapFirmware#1362](https://github.com/Duet3D/RepRapFirmware/issues/1362), linked from the `rrf-differences.md` bullet.

## 37. `G30 P` with a height and no S, or an S below −1, deploys the probe in RRF

`G30 P<n> X Y Z<height>` records the height for the point without probing. RRF's `ExecuteG30` returns at once only when S is −1 or more ([GCodes6.cpp#L77-L85](https://github.com/Duet3D/RepRapFirmware/blob/25ec27aec3420b730b2f558aa0564a40247503d2/src/GCodes/GCodes6.cpp#L77-L85)). With no S, or S below −1, it falls through to `DeployZProbe` with the state left at normal ([GCodes6.cpp#L115-L119](https://github.com/Duet3D/RepRapFirmware/blob/25ec27aec3420b730b2f558aa0564a40247503d2/src/GCodes/GCodes6.cpp#L115-L119)), so `deployprobe.g` runs and nothing ever runs `retractprobe.g`. It looks like a missing `return` rather than a choice. DSF returns before the deploy whatever S is ([GCodeHandler.Probing.cs#L102-L106](../../src/DuetControlServer/Codes/Handlers/GCodeHandler.Probing.cs#L102-L106)), so it neither deploys nor retracts. [G30Tests.G30PWithAHeightRunsNoProbeMacro](../../src/SystemTests/Scenarios/Codes/Probes/G30Tests.cs#L1527) pins that, and `rrf-differences.md` lists it under this decision's number.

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

Decision: (a). RepRapFirmware's behaviour is a bug. Already implemented, and not fragile: the code returns before the deploy whatever S is. Reported as [RepRapFirmware#1361](https://github.com/Duet3D/RepRapFirmware/issues/1361), linked from the `rrf-differences.md` bullet.

## 38. RRF's G30 counts the height map twice when it sets the Z datum

A plain `G30` with a height map loaded sets Z to the trigger height where the probe stopped. RRF sets the machine position through the map as it is ([GCodes4.cpp#L1461-L1464](https://github.com/Duet3D/RepRapFirmware/blob/25ec27aec3420b730b2f558aa0564a40247503d2/src/GCodes/GCodes4.cpp#L1461-L1464)) and only then shifts the map so that it reads zero where the probe is ([GCodes4.cpp#L1465](https://github.com/Duet3D/RepRapFirmware/blob/25ec27aec3420b730b2f558aa0564a40247503d2/src/GCodes/GCodes4.cpp#L1465), [Move::SetZeroHeightError](https://github.com/Duet3D/RepRapFirmware/blob/25ec27aec3420b730b2f558aa0564a40247503d2/src/Movement/Move3.cpp#L153-L169)). The map's height under the nozzle, plus whatever shift an earlier `G30` left, goes into the machine position, and the shift then takes the map's height at the probe off every move as well. Every later move is off by that amount: after the first `G30` on a newly loaded map, by the map's height under the nozzle. It does not show when `G30` is run where the map reads zero, which is the usual case when the map was probed after a `G30` at the same point. `G30 P… S1` ([GCodes4.cpp#L1540-L1544](https://github.com/Duet3D/RepRapFirmware/blob/25ec27aec3420b730b2f558aa0564a40247503d2/src/GCodes/GCodes4.cpp#L1540-L1544)) and the end of a plain `G30` ([GCodes4.cpp#L1519-L1521](https://github.com/Duet3D/RepRapFirmware/blob/25ec27aec3420b730b2f558aa0564a40247503d2/src/GCodes/GCodes4.cpp#L1519-L1521)) only move the datum by the measured height error, which is the bed's machine Z under the probe whatever the map, so they are not affected.

When the question was asked, DSF shifted the map first and then set the machine position, so that the probe's machine Z was its height above the bed under it.

The emulation bench reproduces it (`scripts/emulate.py run g30-datum-with-mesh.yaml`). The map rises 0.05 mm for every mm of X, so it reads 1.0 mm at X20, and the probe has no offset. The probe triggers once Z has come down 5 mm from machine Z 10, so it stops at machine Z 5 in the frame `G92` set, the bed is at 4 there, and Z0 is on the bed at 4:

```yaml
name: g30-datum-with-mesh
boards:
  1: EXP3HC
config: |
  M584 X1.0 Y1.1 Z1.2
  M92 X80 Y80 Z400
  M208 X-100:100 Y-100:100 Z-50:20
  M558 K0 P8 C"1.io2.in" H5 F600 T1200 A1
  G31 K0 P500 X0 Y0 Z1
files:
  sys/slope.csv: |
    RepRapFirmware height map file v2 generated at 2025-01-01 00:00, min error 0.000, max error 0.000, mean 0.000, deviation 0.000
    axis0,axis1,min0,max0,min1,max1,radius,spacing0,spacing1,num0,num1
    X,Y,-50.00,50.00,-50.00,50.00,-1.00,50.00,50.00,3,3
     -2.500,  0.000,  2.500
     -2.500,  0.000,  2.500
     -2.500,  0.000,  2.500
steps:
  - code: G90
  - code: G92 X20 Y0 Z10
  - code: M375 P"slope.csv"
  - code: echo move.axes[2].userPosition, move.axes[2].machinePosition
  - note: the probe triggers once Z has gone 5 mm down, at machine Z 5, where the map reads 1.0 mm
  - drive: { board: 1, port: io2.in, level: high, afterSteps: { driver: 2, steps: 2000 } }
  - code: G30
    timeout: 30s
  - drive: { board: 1, port: io2.in, level: low }
  - code: echo move.axes[2].userPosition, move.axes[2].machinePosition
  - note: Z0 at the probed point
  - code: G1 Z0 F600
  - code: M400
  - code: echo move.axes[2].userPosition, move.axes[2].machinePosition
```

RRF stops the dive after 2000 steps, at 5 mm, and sets Z there to 2 mm rather than to the trigger height of 1 mm. So it lifts only 4 mm (1600 steps) to what it calls Z 6, and `G1 Z0` then comes down 6 mm (2400 steps) to 3 mm, 1 mm into the bed:

```
    3.640000 > G30
    3.642000 CAN 0->1 MovementLinearShaped {"PerDrive":[{"Steps":0},{"Steps":0},{"Steps":-25200},...],...}
    4.218000 CAN 0->1 StopMovement {"WhichDrives":4}
    4.280000 CAN 0->1 MovementLinearShaped {"PerDrive":[{"Steps":0},{"Steps":0},{"Steps":1600},...],...}
    4.660000 < (empty)
    4.900000 < 6.000 6.000
    4.980000 > G1 Z0 F600
    4.990000 CAN 0->1 MovementLinearShaped {"PerDrive":[{"Steps":0},{"Steps":0},{"Steps":-2400},...],...}
```

Options:

- **(a)** Keep DSF's behaviour and file an RRF issue to link from its `rrf-differences.md` bullet.
- **(b)** Keep DSF's behaviour without an RRF issue.
- **(c)** Follow RRF: set the machine position through the map before shifting it.
- **(d)** Refuse to probe with `G30` while a height map is loaded, saying to disable it with `G29 S2`, and file an RRF issue for RepRapFirmware's double count.

Decision: (d). Every height `G30` measures is then measured against the bed itself, and DSF needs no map shift at all, so `BedCompensation` lost its `zShift`. The refusal comes before the probe is deployed or anything moves ([GCodeHandler.Probing.cs#L114-L117](../../src/DuetControlServer/Codes/Handlers/GCodeHandler.Probing.cs#L114-L117)); `G30 P` with a height still records it, and `G29 S0` clears the map before probing, as RepRapFirmware does. [G30Tests.G30WithAHeightMapLoadedIsRefused](../../src/SystemTests/Scenarios/Codes/Probes/G30Tests.cs#L1206) pins it and `rrf-differences.md` lists it under this decision's number. A machine whose `config.g` loads a map before homing Z with `G30` cannot home until the map is disabled; that is accepted. Implemented as one check, and not fragile. Reported as [RepRapFirmware#1363](https://github.com/Duet3D/RepRapFirmware/issues/1363), linked from the `rrf-differences.md` bullet.

## 39. RRF's G30 S-2 ignores the one tap it makes with fast-then-slow probing

With fast-then-slow probing (`M558 F` with a second speed lower than the first), `G30 S-1`, `S-2` and `S-3` make only the fast tap. RRF does not count the fast tap's height error ([GCodes4.cpp#L1439-L1443](https://github.com/Duet3D/RepRapFirmware/blob/25ec27aec3420b730b2f558aa0564a40247503d2/src/GCodes/GCodes4.cpp#L1439-L1443)), so `S-2` sets the tool's Z offset to minus whatever height error an earlier probe left, 0 after a reset ([GCodes4.cpp#L1576-L1587](https://github.com/Duet3D/RepRapFirmware/blob/25ec27aec3420b730b2f558aa0564a40247503d2/src/GCodes/GCodes4.cpp#L1576-L1587)), and marks it probed. `S-1` and `S-3` use the fast tap's stopped height ([GCodes4.cpp#L1567-L1574](https://github.com/Duet3D/RepRapFirmware/blob/25ec27aec3420b730b2f558aa0564a40247503d2/src/GCodes/GCodes4.cpp#L1567-L1574)). When the question was asked, DSF set the offset from the fast tap's stopped height, as `S-3` sets the trigger height from it.

The emulation bench reproduces it (`scripts/emulate.py run g30-s2-fast-then-slow.yaml`). The tool's Z offset of −0.4 puts machine Z at 10.4 after `G92 Z10`, and the probe triggers once Z has come down 5 mm:

```yaml
name: g30-s2-fast-then-slow
boards:
  1: EXP3HC
config: |
  M584 X1.0 Y1.1 Z1.2
  M92 X80 Y80 Z400
  M208 X-100:100 Y-100:100 Z-50:20
  M558 K0 P8 C"1.io2.in" H5 F600:120 T1200 A1
  G31 K0 P500 X0 Y0 Z1
  M558 K1 P0 H5 F600 T1200
  M563 P0 S"probe tool"
  G10 P0 Z-0.4
steps:
  - code: G90
  - code: T0
  - code: G92 X0 Y0 Z10
  - note: the probe triggers once Z has gone 5 mm down, 4 mm above the trigger height
  - drive: { board: 1, port: io2.in, level: high, afterSteps: { driver: 2, steps: 2000 } }
  - code: G30 S-2
    timeout: 30s
  - drive: { board: 1, port: io2.in, level: low }
  - code: echo sensors.probes[0].lastStopHeight, tools[0].offsets[2]
  - note: a G30 P point with its height given, on the manual probe
  - code: G30 K1 P0 X10 Y20 Z0.3 S-1
```

RRF stops at 5.4 mm, 4.4 mm above the trigger height, and sets the offset to 0 rather than −4.4:

```
    3.540000 > G30 S-2
    3.542000 CAN 0->1 MovementLinearShaped {"PerDrive":[{"Steps":0},{"Steps":0},{"Steps":-25760},...],...}
    4.118000 CAN 0->1 StopMovement {"WhichDrives":4}
    4.200000 < (empty)
    4.280000 OM sensors.probes[0].lastStopHeight: 0 -> 5.4
    4.280000 OM tools[0].offsets[2]: -0.4 -> 2.874e-16
    4.280000 OM tools[0].offsetsProbed: 0 -> 4
    4.440000 < 5.400 2.874e-16
```

Options:

- **(a)** Set the offset from the stopped height, as `S-3` sets the trigger height, and file an RRF issue to link from its `rrf-differences.md` bullet.
- **(b)** The same without an RRF issue.
- **(c)** Refuse `G30 S-2` with fast-then-slow probing.
- **(d)** Follow RRF: use the height error an earlier probe left.
- **(e)** Tap for `S-1`, `S-2` and `S-3` as for every other `G30`: the uncounted fast tap, then up to `M558 A` taps until two agree, a lift after every tap, and the accepted mean as the height they report or apply. File an RRF issue for RepRapFirmware to do the same.

Decision: (e). Every S value then goes through the one tap loop, so the fast tap is never the one applied. `S-1`, `S-2` and `S-3` apply nothing if a tap did not trigger, and apply the mean with "Z probe readings not consistent" when the taps never agree, as a plain `G30` sets the datum ([GCodeHandler.Probing.cs#L928](../../src/DuetControlServer/Codes/Handlers/GCodeHandler.Probing.cs#L928)). [G30Tests.TheSParametersTapAndLiftAsAPlainG30Does](../../src/SystemTests/Scenarios/Codes/Probes/G30Tests.cs#L1060) and [G30Tests.G30S2WithFastThenSlowProbingSetsTheOffsetFromTheSlowTap](../../src/SystemTests/Scenarios/Codes/Probes/G30Tests.cs#L1218) pin it, and `rrf-differences.md` lists it under this decision's number. Implemented, simpler than the tap-once path it replaced, and not fragile. Reported as [RepRapFirmware#1364](https://github.com/Duet3D/RepRapFirmware/issues/1364), linked from the `rrf-differences.md` bullet. Decision 43 later stopped `S-1`, `S-2` and `S-3` applying readings that never agree, and decision 44 ends every `G30` at a tap that does not trigger, with no lift.

## 40. Where G30 S-1, S-2 and S-3 lift to when the Z datum is wrong

Decision 39 made `G30 S-1`, `S-2` and `S-3` lift after every tap as a plain `G30` does, to the probe's dive height above Z0 ([ProbeTaps.StartingHeight](../../src/DuetControlServer/Motion/ProbeTaps.cs#L178), RRF's [ZProbe::GetStartingHeight](https://github.com/Duet3D/RepRapFirmware/blob/25ec27aec3420b730b2f558aa0564a40247503d2/src/Endstops/ZProbe.cpp#L222-L226) as [probingAtPoint4a](https://github.com/Duet3D/RepRapFirmware/blob/25ec27aec3420b730b2f558aa0564a40247503d2/src/GCodes/GCodes4.cpp#L1489) uses it). A plain `G30` has just made the stop the trigger height, so its lift always goes up by the dive height. The S values leave the datum alone, so the lift is measured from a Z0 that may be wrong. If the probe stops more than the dive height above Z0, the "lift" moves the head down, into the bed. `G30 S-1` is often run to find out how far the bed is from where Z says it is, which is when the datum is most likely to be wrong. RRF's `G30 P` and `G29` points lift the same way, but they are run once Z has been set by probing. [G30Tests.TheSParametersTapAndLiftAsAPlainG30Does](../../src/SystemTests/Scenarios/Codes/Probes/G30Tests.cs#L1060) covered only a datum that is right.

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

RRF leaves the head at Z15. DSF, when the question was asked, moved it 3600 steps (9 mm) down to Z6, 8 mm into the bed:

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

Decision: (a). The tap that would have set the datum records where it would have put Z0 ([ProbeTaps.FoundBed](../../src/DuetControlServer/Motion/ProbeTaps.cs#L101)), and every lift is measured from it ([ProbeTaps.LiftHeight](../../src/DuetControlServer/Motion/ProbeTaps.cs#L154)), so `S-1`, `S-2` and `S-3` move the head as a plain `G30` does, while the height they report or apply is still measured from the datum. `G30 P` and `G29` lift as RRF does. [G30Tests.G30S1WithAWrongDatumLiftsFromWhereTheProbeStopped](../../src/SystemTests/Scenarios/Codes/Probes/G30Tests.cs) pins it, and `rrf-differences.md` lists it under this decision's number. Implemented, a small change, and not fragile. Reported as part of [RepRapFirmware#1364](https://github.com/Duet3D/RepRapFirmware/issues/1364).

## 41. Fast-then-slow probing makes its fast tap only when it is needed, and later dives stop short of the full depth

With fast-then-slow probing (`M558 F` with a second speed lower than the first), RRF's `G30` makes the uncounted fast tap whatever the head's height ([GCodes6.cpp#L106](https://github.com/Duet3D/RepRapFirmware/blob/25ec27aec3420b730b2f558aa0564a40247503d2/src/GCodes/GCodes6.cpp#L106)), so a head already close to the bed makes a fast impact that tells it nothing a slow tap would not. Every tap of a homed Z, the fast one and the slow ones, dives to `AxisMinimum - GetDiveHeight(-1) + trigger height` ([GCodes4.cpp#L1395-L1397](https://github.com/Duet3D/RepRapFirmware/blob/25ec27aec3420b730b2f558aa0564a40247503d2/src/GCodes/GCodes4.cpp#L1395-L1397)), so a slow tap whose probe fails to trigger runs the first dive height below Z0 even though the tap before it has just found the bed. Agreed in the session that ported `G30`, after the plain `G30` sequence was walked through:

- **(a)** Make the fast tap only when Z is not homed, or when the head starts above where the slow taps start (the probe's second dive height above the trigger height, or its first if that is lower). The first tap of a `G30` dives as far as it does now, so skipping the fast tap costs time and never reach: a datum set wrongly with `G92` leaves the bed out of reach whether the tap is fast or slow, as it does in RRF.
- **(b)** Once a tap of a `G30` without `P` has found the bed, dive no lower than the second dive height below the trigger point it found, and never lower than RRF's target. The limit comes from a tap that touched the bed, so a wrong datum does not shorten it; a fast tap that triggered early (debris, noise) can make the next slow tap end short of the bed, which fails as "Probe was not triggered" with the head above the bed.
- **(c)** Keep RRF's behaviour.

Decision: (a) and (b), for plain `G30` and `G30 S-1`, `S-2` and `S-3`, which measure from where the bed was found as decision 40 has them lift. `G30 P` has no fast tap, and it and `G29` dive as RRF does. [GCodeHandler.FastTapNeededAsync](../../src/DuetControlServer/Codes/Handlers/GCodeHandler.Probing.cs#L225) and [ProbeTaps.LowestDive](../../src/DuetControlServer/Motion/ProbeTaps.cs#L164) implement it; [G30Tests.FastThenSlowProbingSkipsTheFastTapBelowWhereTheSlowTapsStart](../../src/SystemTests/Scenarios/Codes/Probes/G30Tests.cs), [G30Tests.TapsAfterTheBedIsFoundDiveNoFurtherThanTheSecondDiveHeightBelowIt](../../src/SystemTests/Scenarios/Codes/Probes/G30Tests.cs) and [G30Tests.G30S1TapsAfterTheBedIsFoundDiveNoFurtherThanTheSecondDiveHeightBelowIt](../../src/SystemTests/Scenarios/Codes/Probes/G30Tests.cs) pin it, and `rrf-differences.md` lists it under this decision's number. Implemented, small, and not fragile. Reported as part of [RepRapFirmware#1364](https://github.com/Duet3D/RepRapFirmware/issues/1364).

## 42. RRF's G30 H lowers the lift between taps by H

`G30 H` is a height correction. RRF takes it off every tap's stopped height ([GCodes4.cpp#L1438-L1443](https://github.com/Duet3D/RepRapFirmware/blob/25ec27aec3420b730b2f558aa0564a40247503d2/src/GCodes/GCodes4.cpp#L1438-L1443)), and between taps it lifts to `GetStartingHeight` with that height error ([GCodes4.cpp#L1489](https://github.com/Duet3D/RepRapFirmware/blob/25ec27aec3420b730b2f558aa0564a40247503d2/src/GCodes/GCodes4.cpp#L1489)), so the head rises H less than the second dive height above where the probe stopped. With H above the second dive height, the "lift" drives the triggered probe further into the bed. This affects every `G30` with H that taps more than once: plain `G30`, `G30 P`, and `G30 S-1`, `S-2` and `S-3`, which DSF taps as a plain `G30` does (decision 39). When this was found in review, DSF lifted as RRF does ([ProbeTaps.LiftHeight](../../src/DuetControlServer/Motion/ProbeTaps.cs#L154)).

The emulation bench reproduces it (`scripts/emulate.py run g30-h-lift.yaml`). The first tap triggers 15 mm down and sets Z to the trigger height, 1. The probe clears during the 1 mm lift, and the second tap triggers 0.46 mm after it starts:

```yaml
name: g30 h lift
stacks: [rrf, dsf]
boards:
  1: EXP3HC
config: |
  M584 X1.0 Y1.1 Z1.2
  M92 X80 Y80 Z400
  M208 X-100:100 Y-100:100 Z-50:50
  M558 K0 P8 C"1.io2.in" H5:1 F600 T1200 A3 S0.01
  G31 K0 P500 X0 Y0 Z1
steps:
  - code: G90
  - code: G92 X0 Y0 Z30
  - note: the first tap triggers 15 mm down and sets Z to the trigger height, 1; the probe clears during the 1 mm lift and the second tap triggers soon after it starts
  - drive: { board: 1, port: io2.in, level: high, afterSteps: { driver: 2, steps: 6000 } }
  - drive: { board: 1, port: io2.in, level: low, afterSteps: { driver: 2, steps: 6300 } }
  - drive: { board: 1, port: io2.in, level: high, afterSteps: { driver: 2, steps: 6600 } }
  - code: G30 H2
    timeout: 30s
  - code: M400
  - drive: { board: 1, port: io2.in, level: low }
  - code: echo move.axes[2].machinePosition
```

RRF's second tap stops at Z 1.54, records a stopped height of 1.54 − 2 = −0.46, and then moves 400 steps (1 mm) down to Z 0.54 with the probe still triggered. The third tap then finds it already triggered:

```
    3.520000 > G30 H2
    3.522000 CAN 0->1 MovementLinearShaped {... Z steps -33600 ...}
    5.097001 INPUT 1.io2.in high (scripted)
    5.098000 CAN 0->1 StopMovement {"WhichDrives":4}
    5.160000 CAN 0->1 MovementLinearShaped {... Z steps 400 ...}
    5.297570 INPUT 1.io2.in low (scripted)
    5.354000 CAN 0->1 MovementLinearShaped {... Z steps -22400 ...}
    5.475001 INPUT 1.io2.in high (scripted)
    5.476000 CAN 0->1 StopMovement {"WhichDrives":4}
    5.538000 CAN 0->1 MovementLinearShaped {... Z steps -400 ...}
    5.760000 < error: G30: probe already triggered before probing move started
    5.840000 OM sensors.probes[0].lastStopHeight: 0 -> -0.460
    6.120000 < 0.540
```

Options:

- **(a)** Take H off the height each tap measures, which is what is reported, applied or used to set the datum, but not off where the head lifts to. Every lift between taps then rises by the second dive height, as without H.
- **(b)** Keep RRF's behaviour.

Decision: (a), asked for in the review of the `G30` port. [ProbeTaps](../../src/DuetControlServer/Motion/ProbeTaps.cs) takes H and keeps each tap's height error without it for the lifts. [ProbeTapsTests.TheHeightOffsetIsTakenOffTheReadingButNotTheLift](../../src/UnitTests/Motion/ProbeTapsTests.cs) and [G30Tests.G30HIsNotTakenOffTheLiftBetweenTaps](../../src/SystemTests/Scenarios/Codes/Probes/G30Tests.cs) pin it, and `rrf-differences.md` lists it under this decision's number. On the same bench, DSF's second tap now lifts 400 steps up, to Z 2.54. Implemented, small, and not fragile. Reported as part of [RepRapFirmware#1383](https://github.com/Duet3D/RepRapFirmware/issues/1383).

## 43. G30 S-2 and S-3 apply nothing from readings that never agree

Decision 39 has `G30 S-1`, `S-2` and `S-3` tap as a plain `G30` does, until two taps agree within `M558 S` or `M558 A` runs out. When they run out, a plain `G30` sets the datum from the mean and fails with "Z probe readings not consistent", as RRF does ([GCodes6.cpp#L1021-L1029](https://github.com/Duet3D/RepRapFirmware/blob/25ec27aec3420b730b2f558aa0564a40247503d2/src/GCodes/GCodes6.cpp#L1021-L1029)). `S-2` and `S-3` did the same with the tool's Z offset and the probe's trigger height, so a user who saw only the error would not know either had changed. RRF taps once for them, so its readings cannot disagree.

Options:

- **(a)** Apply nothing, as after a tap that does not trigger, and fail with "Z probe readings not consistent".
- **(b)** Apply the mean, and put the error and the message saying what was set in one reply.

Decision: (a), asked for in the review of the `G30` port. `S-1` reports nothing then either: the reply is the error, and `sensors.probes[].lastStopHeight` holds the last tap's stopped height rather than the mean. [GCodeHandler.HandleProbeAsync](../../src/DuetControlServer/Codes/Handlers/GCodeHandler.Probing.cs#L161) implements it; [G30Tests.G30S2AndS3WithReadingsThatNeverAgreeChangeNothing](../../src/SystemTests/Scenarios/Codes/Probes/G30Tests.cs) pins it, and `rrf-differences.md` lists it under this decision's number. Implemented, a one-line change, and not fragile. Decision 44 later made a plain `G30` and `G30 P` apply nothing either. Reported in a [comment on RepRapFirmware#1364](https://github.com/Duet3D/RepRapFirmware/issues/1364#issuecomment-7842509679).

## 44. A `G30` that fails changes nothing, and `G29` stops at a point whose readings never agree

RRF's plain `G30` sets the Z datum and homes Z from the first tap that triggers, the uncounted fast tap included ([GCodes4.cpp#L1459-L1471](https://github.com/Duet3D/RepRapFirmware/blob/25ec27aec3420b730b2f558aa0564a40247503d2/src/GCodes/GCodes4.cpp#L1459-L1471)), and nothing that happens afterwards undoes it: a later tap that does not trigger, or a probe already triggered before one. When no two taps agree within `M558 S` after `M558 A` taps, it reports "Z probe readings not consistent" as an error but accepts their mean ([GCodes6.cpp#L1021-L1031](https://github.com/Duet3D/RepRapFirmware/blob/25ec27aec3420b730b2f558aa0564a40247503d2/src/GCodes/GCodes6.cpp#L1021-L1031)): a plain `G30` and `G30 P` with S1 set the datum from it, `G30 P` records it as a good point ([GCodes4.cpp#L1512-L1522](https://github.com/Duet3D/RepRapFirmware/blob/25ec27aec3420b730b2f558aa0564a40247503d2/src/GCodes/GCodes4.cpp#L1512-L1522)), and `G29` stores it in the height map, which it then uses and saves ([GCodes4.cpp#L1047-L1063](https://github.com/Duet3D/RepRapFirmware/blob/25ec27aec3420b730b2f558aa0564a40247503d2/src/GCodes/GCodes4.cpp#L1047-L1063)). So `G28 Z` with a `G30` in `homez.g` reports an error and leaves Z homed. When the question was asked, DSF did the same.

`G30` averaging is deliberate: 1.21RC2 changed it from a probing error to a warning ([14481210](https://github.com/Duet3D/RepRapFirmware/commit/144812104)), and `SetError` later made the warning an error. `G29` stopped with the error up to 3.4, until [7e44e6b3](https://github.com/Duet3D/RepRapFirmware/commit/7e44e6b31895e65217286ef6218a447a70896a7e) (3.5.0) merged its check with that of `G30`.

The emulation bench reproduces both. `scripts/emulate.py run g30-inconsistent.yaml`:

```yaml
name: g30 readings never agree
stacks: [rrf]
boards:
  1: EXP3HC
config: |
  M584 X1.0 Y1.1 Z1.2
  M92 X80 Y80 Z400
  M208 X-100:100 Y-100:100 Z-50:20
  M558 K0 P8 C"1.io2.in" H5 F600 T1200 A2 S0.1
  G31 K0 P500 X0 Y0 Z1
files:
  sys/homez.g: |
    G30
steps:
  - code: G90
  - code: G92 X0 Y0
  - code: echo move.axes[2].homed, move.axes[2].machinePosition
  - note: homez.g runs G30. The first tap triggers 5 mm down; the probe clears during the 5 mm lift, and the second tap triggers 6 mm below that
  - drive: { board: 1, port: io2.in, level: high, afterSteps: { driver: 2, steps: 2000 } }
  - drive: { board: 1, port: io2.in, level: low, afterSteps: { driver: 2, steps: 3000 } }
  - drive: { board: 1, port: io2.in, level: high, afterSteps: { driver: 2, steps: 6416 } }
  - code: G28 Z
    timeout: 60s
  - drive: { board: 1, port: io2.in, level: low }
  - code: echo move.axes[2].homed, move.axes[2].machinePosition
  - note: the same two taps with G30 P and S1, which also sets the datum
  - code: G92 Z6
  - drive: { board: 1, port: io2.in, level: high, afterSteps: { driver: 2, steps: 2000 } }
  - drive: { board: 1, port: io2.in, level: low, afterSteps: { driver: 2, steps: 3000 } }
  - drive: { board: 1, port: io2.in, level: high, afterSteps: { driver: 2, steps: 6416 } }
  - code: G30 P0 X0 Y0 Z-99999 S1
    timeout: 60s
  - drive: { board: 1, port: io2.in, level: low }
  - code: echo move.axes[2].machinePosition
```

```
    3.640000 > G28 Z
    5.900000 < error: G30: Z probe readings not consistent
    6.140000 > echo move.axes[2].homed, move.axes[2].machinePosition
    6.180000 < true 6.500
    6.640000 > G30 P0 X0 Y0 Z-99999 S1
    8.900000 < error: G30: Z probe readings not consistent
    9.080000 > echo move.axes[2].machinePosition
    9.120000 < 6.500
```

`scripts/emulate.py run g29-inconsistent.yaml`:

```yaml
name: g29 readings never agree at one point
stacks: [rrf]
boards:
  1: EXP3HC
config: |
  M584 X1.0 Y1.1 Z1.2
  M92 X80 Y80 Z400
  M208 X-100:100 Y-100:100 Z-50:20
  M558 K0 P8 C"1.io2.in" H5 F600 T1200 A2 S0.1
  G31 K0 P500 X0 Y0 Z1
  M557 X0:20 Y0:20 S20
steps:
  - code: G90
  - code: G92 X0 Y0 Z6
  - note: four points of two taps each. Every tap triggers 5 mm down except the second tap at the second point, which triggers 6 mm down
  - drive: { board: 1, port: io2.in, level: high, afterSteps: { driver: 2, steps: 2000 } }
  - drive: { board: 1, port: io2.in, level: low, afterSteps: { driver: 2, steps: 3000 } }
  - drive: { board: 1, port: io2.in, level: high, afterSteps: { driver: 2, steps: 6016 } }
  - drive: { board: 1, port: io2.in, level: low, afterSteps: { driver: 2, steps: 7016 } }
  - drive: { board: 1, port: io2.in, level: high, afterSteps: { driver: 2, steps: 10032 } }
  - drive: { board: 1, port: io2.in, level: low, afterSteps: { driver: 2, steps: 11032 } }
  - drive: { board: 1, port: io2.in, level: high, afterSteps: { driver: 2, steps: 14448 } }
  - drive: { board: 1, port: io2.in, level: low, afterSteps: { driver: 2, steps: 15448 } }
  - drive: { board: 1, port: io2.in, level: high, afterSteps: { driver: 2, steps: 18864 } }
  - drive: { board: 1, port: io2.in, level: low, afterSteps: { driver: 2, steps: 19864 } }
  - drive: { board: 1, port: io2.in, level: high, afterSteps: { driver: 2, steps: 22880 } }
  - drive: { board: 1, port: io2.in, level: low, afterSteps: { driver: 2, steps: 23880 } }
  - drive: { board: 1, port: io2.in, level: high, afterSteps: { driver: 2, steps: 26896 } }
  - drive: { board: 1, port: io2.in, level: low, afterSteps: { driver: 2, steps: 27896 } }
  - drive: { board: 1, port: io2.in, level: high, afterSteps: { driver: 2, steps: 30912 } }
  - code: G29
    timeout: 120s
  - drive: { board: 1, port: io2.in, level: low }
  - code: echo move.compensation.type, move.compensation.file, move.compensation.meshDeviation.mean, move.compensation.meshDeviation.deviation
```

```
    4.480000 > G29
   16.220000 < error: G29: Z probe readings not consistent
   16.300000 OM move.compensation.file: null -> "0:/sys/heightmap.csv"
   16.300000 OM move.compensation.type: "none" -> "mesh"
```

Options:

- **(a)** A `G30` that ends with an error changes neither the datum nor the homed flag, and a `G30 P` point that fails is a probing error. `G29` stops at the point, with no height map loaded or saved.
- **(b)** As (a) for `G30`, but `G29` still uses the mean, so that one noisy point does not lose the whole map.
- **(c)** Keep RRF's behaviour.

Decision: (a), asked for in the review of the `G30` port. `M558 S0` still averages every tap without an error. The datum is set once the readings have been accepted ([GCodeHandler.HandleProbeAsync](../../src/DuetControlServer/Codes/Handlers/GCodeHandler.Probing.cs#L181)), and until then every `G30` without `P` lifts and dives from where the first tap found the bed, as decision 40 had `S-1`, `S-2` and `S-3` do, so nothing has to be put back when it fails. Two consequences: `sensors.probes[].lastStopHeight` is measured from the old datum for every tap, where RRF's is measured from the new one after the first, and the macros of a BLTouch run between the taps of an unhomed Z while Z is still not homed. A machine whose probe is noisier than `M558 S` no longer homes until the tolerance is raised. [G30Tests.AFailedG30LeavesTheDatumOfAHomedZ](../../src/SystemTests/Scenarios/Codes/Probes/G30Tests.cs), [G30Tests.G28FailsWhenItsG30DoesAfterTheFirstTap](../../src/SystemTests/Scenarios/Codes/Probes/G30Tests.cs), [G30Tests.AG30PPointWhoseReadingsNeverAgreeIsAProbingError](../../src/SystemTests/Scenarios/Codes/Probes/G30Tests.cs) and [G29Tests.G29StopsAtAPointWhoseReadingsNeverAgree](../../src/SystemTests/Scenarios/Codes/Probes/G29Tests.cs) pin it, and `rrf-differences.md` lists it under this decision's number. Implemented, simpler than what it replaced, and not fragile. Reported as [RepRapFirmware#1382](https://github.com/Duet3D/RepRapFirmware/issues/1382) for `G30` and [RepRapFirmware#1381](https://github.com/Duet3D/RepRapFirmware/issues/1381) for `G29`.

`G30` also stops at the first tap that does not trigger, whatever `S` or `P` asks for: no lift, no more taps, the probe retracted and a `G30 P` point recorded as a probing error. RRF does the same since [b88a5b6e](https://github.com/Duet3D/RepRapFirmware/commit/b88a5b6e3e6ec5d570b88a319ffc159da589cbe6) ([RepRapFirmware#1302](https://github.com/Duet3D/RepRapFirmware/issues/1302)), which is newer than the commit the submodule pins, where `G30` lifts and taps again: with Z not homed, the lift was worked out from a Z 1.1 times the axis length below where the head started, and drove the axis to the other end of its travel. It is therefore not listed in `rrf-differences.md`, and regression references recorded before that commit show a lift after the missed tap that DSF does not make. [G30Tests.G30StopsWhereTheDiveEndedWhenTheProbeDoesNotTrigger](../../src/SystemTests/Scenarios/Codes/Probes/G30Tests.cs) and [G30Tests.G30WithZNotHomedStopsWhenTheProbeDoesNotTrigger](../../src/SystemTests/Scenarios/Codes/Probes/G30Tests.cs) pin it.

## 45. `G30 H` without `P` counts on every tap

RRF takes H off every tap's stopped height, but the first tap of a plain `G30` then sets Z to the trigger height without H and zeroes the height error ([GCodes4.cpp#L1438-L1443](https://github.com/Duet3D/RepRapFirmware/blob/25ec27aec3420b730b2f558aa0564a40247503d2/src/GCodes/GCodes4.cpp#L1438-L1443), [GCodes4.cpp#L1459-L1471](https://github.com/Duet3D/RepRapFirmware/blob/25ec27aec3420b730b2f558aa0564a40247503d2/src/GCodes/GCodes4.cpp#L1459-L1471)). H is lost from that tap and kept by the later ones, so the result depends on the number of taps. `G30 P` has no such reset and counts H on every tap. The wiki documents H for `G30 P` only, as a correction for a trigger height that varies with the probe point. When the question was asked, DSF did as RRF does.

The emulation bench reproduces it (`scripts/emulate.py run g30-h-taps.yaml`). The probe triggers at the same height on every tap and the lift ends 5 mm above it, so Z should read 5 + 1 + 0.6 = 6.6 each time:

```yaml
name: g30 h by tap count
stacks: [rrf]
boards:
  1: EXP3HC
config: |
  M584 X1.0 Y1.1 Z1.2
  M92 X80 Y80 Z400
  M208 X-100:100 Y-100:100 Z-50:20
  M558 K0 P8 C"1.io2.in" H5 F600 T1200 A1 S0.8
  G31 K0 P500 X0 Y0 Z1
steps:
  - code: G90
  - note: one tap, which triggers 5 mm down
  - code: G92 X0 Y0 Z6
  - drive: { board: 1, port: io2.in, level: high, afterSteps: { driver: 2, steps: 2000 } }
  - code: G30 H0.6
    timeout: 60s
  - drive: { board: 1, port: io2.in, level: low }
  - code: echo move.axes[2].machinePosition
  - note: two taps at the same height, with a tolerance above H
  - code: M558 K0 A2 S0.8
  - code: G92 Z6
  - drive: { board: 1, port: io2.in, level: high, afterSteps: { driver: 2, steps: 2000 } }
  - drive: { board: 1, port: io2.in, level: low, afterSteps: { driver: 2, steps: 3000 } }
  - drive: { board: 1, port: io2.in, level: high, afterSteps: { driver: 2, steps: 6016 } }
  - code: G30 H0.6
    timeout: 60s
  - drive: { board: 1, port: io2.in, level: low }
  - code: echo move.axes[2].machinePosition
  - note: two taps at the same height, with a tolerance below H
  - code: M558 K0 A2 S0.1
  - code: G92 Z6
  - drive: { board: 1, port: io2.in, level: high, afterSteps: { driver: 2, steps: 2000 } }
  - drive: { board: 1, port: io2.in, level: low, afterSteps: { driver: 2, steps: 3000 } }
  - drive: { board: 1, port: io2.in, level: high, afterSteps: { driver: 2, steps: 6016 } }
  - code: G30 H0.6
    timeout: 60s
  - drive: { board: 1, port: io2.in, level: low }
  - code: echo move.axes[2].machinePosition
  - note: the same two taps with G30 P and S1, which sets the datum too
  - code: G92 Z6
  - drive: { board: 1, port: io2.in, level: high, afterSteps: { driver: 2, steps: 2000 } }
  - drive: { board: 1, port: io2.in, level: low, afterSteps: { driver: 2, steps: 3000 } }
  - drive: { board: 1, port: io2.in, level: high, afterSteps: { driver: 2, steps: 6016 } }
  - code: G30 P0 X0 Y0 Z-99999 H0.6 S1
    timeout: 60s
  - drive: { board: 1, port: io2.in, level: low }
  - code: echo move.axes[2].machinePosition
```

| Taps | `M558 S` | Code | Reply | Z after the lift |
|---:|---:|---|---|---:|
| 1 | 0.8 | `G30 H0.6` | (empty) | 6.000 |
| 2 | 0.8 | `G30 H0.6` | (empty) | 6.300 |
| 2 | 0.1 | `G30 H0.6` | error: G30: Z probe readings not consistent | 6.300 |
| 2 | 0.1 | `G30 P0 X0 Y0 Z-99999 H0.6 S1` | (empty) | 6.600 |

Options:

- **(a)** Take H off every tap, so that Z reads the trigger height plus H where the probe stopped.
- **(b)** Refuse H without `P`, where it is not documented.
- **(c)** Keep RRF's behaviour. With decision 44, a `G30 H` with `M558 A2` and H above `M558 S` would then always fail.

Decision: (a), asked for in the review of the `G30` port. Decision 44's change implements it, since the first tap no longer resets the height error. [G30Tests.G30HMovesTheDatumWhateverTheNumberOfTaps](../../src/SystemTests/Scenarios/Codes/Probes/G30Tests.cs) and [ProbeTapsTests.TheHeightOffsetDoesNotKeepTapsFromAgreeing](../../src/UnitTests/Motion/ProbeTapsTests.cs) pin it, and `rrf-differences.md` lists it under this decision's number. Implemented, and not fragile. Reported as [RepRapFirmware#1383](https://github.com/Duet3D/RepRapFirmware/issues/1383).

## 47. A tool may not map X, Y or Z onto another of those three

`M563` accepts a tool that maps X, Y or Z onto another of those axes, such as `M563 P0 X1 Y0` to swap X and Y, as long as no axis is in two maps. RRF's `ToolOffsetTransform` leaves X, Y or Z unchanged unless its own letter maps onto it ([GCodes.cpp#L5010-L5013](https://github.com/Duet3D/RepRapFirmware/blob/25ec27aec3420b730b2f558aa0564a40247503d2/src/GCodes/GCodes.cpp#L5010-L5013)), so such a map silently does nothing: with that tool `G1 X10` moves no axis and replies with nothing, and `G92 X60` leaves both machine positions alone. DSF's transform has the same rule ([ToolTransform.Apply](../../src/DuetControlServer/Motion/ToolTransform.cs#L81)) and does the same on the bench, except that `G92 X60` homes Y, the axis X is mapped onto, where RRF homes X. No scenario covers it.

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

Decision: (b). A map of X, Y or Z may include its own axis and axes other than X, Y and Z, and nothing else: `X0:3` and `Z3` are accepted, `X1 Y0` and `X0:1` are refused. It is refused with the other map refusals that come before the old tool is deleted, so the old tool is kept. The error says which map and why: "Cannot map X to the Y axis, because X, Y and Z can only be mapped to their own axes and to axes other than X, Y and Z". [RefuseMapOntoAnotherOfXyz](../../src/DuetControlServer/Codes/Handlers/MCodeHandler.Tools.cs#L178) makes the check, after the overlap check in [HandleDefineToolAsync](../../src/DuetControlServer/Codes/Handlers/MCodeHandler.Tools.cs#L149). [M563Tests.M563RefusesAMapOfXYOrZOntoAnotherOfThem](../../src/SystemTests/Scenarios/Codes/Tools/M563Tests.cs#L599) pins it, and `rrf-differences.md` lists it under this decision's number. It is not fragile. RRF issue: [RepRapFirmware#1387](https://github.com/Duet3D/RepRapFirmware/issues/1387).

## 48. A `G53` move takes the Z hop off the axes it names

With firmware retraction, `G10` lifts every axis of the selected tool's Z map by the tool's Z hop, and `G11` lowers them all by it again ([GCodes4.cpp#L1791-L1806](https://github.com/Duet3D/RepRapFirmware/blob/25ec27aec3420b730b2f558aa0564a40247503d2/src/GCodes/GCodes4.cpp#L1791-L1806), [GCodes.cpp#L4623-L4633](https://github.com/Duet3D/RepRapFirmware/blob/25ec27aec3420b730b2f558aa0564a40247503d2/src/GCodes/GCodes.cpp#L4623-L4633)). The tool records one hop for all of them (`Tool::GetActualZHop`). Once a `G53` move ignores the hop (decision 32), an axis it moves is at the machine position it names and is no longer lifted, so a `G11` that lowered it by the hop would put it below where `G53` sent it. RRF's `G53` keeps the hop, so the question does not arise there.

Asked by the maintainer with decisions 32 and 33: "`G53 G1 ...` of an axis that is currently hopped should unhop that axis (generalised for when tool zhop isn't just in Z)".

The emulation bench shows RRF's behaviour with a tool whose Z map is Z and U (`scripts/emulate.py run g53-hop-babystep.yaml --stack rrf`):

```yaml
name: g53-hop-babystep
boards:
  1: EXP3HC
  2: EXP3HC
config: |
  M584 X1.0 Y1.1 Z1.2 U2.0 E2.1
  M92 X80 Y80 Z400 U400 E420
  M302 P1
  M564 H0 S0
  M563 P0 D0 S"hop" Z2:3
  G10 P0 X3 Z-1 U-1
  M207 S1 F600 Z2
  G92 X0 Y0 Z10 U10
steps:
  - code: T0 P0
  - note: babystepping on X and Z
  - code: M290 X0.3 Z0.5
  - code: G53 G1 X10 Z5 U5 F3000
  - code: M400
  - code: echo move.axes[0].babystep, move.axes[0].userPosition, move.axes[0].machinePosition, move.axes[2].babystep, move.axes[2].userPosition, move.axes[2].machinePosition
  - code: M290 R0 X0 Z0
  - code: M400
  - note: the Z hop applies to Z and U, the tool's Z map
  - code: G53 G1 Z10 U10
  - code: M400
  - code: G10
  - code: M400
  - code: echo tools[0].isRetracted, move.axes[2].userPosition, move.axes[2].machinePosition, move.axes[3].userPosition, move.axes[3].machinePosition
  - code: G53 G1 U5
  - code: M400
  - code: echo move.axes[2].userPosition, move.axes[2].machinePosition, move.axes[3].userPosition, move.axes[3].machinePosition
  - code: G11
  - code: M400
  - code: echo tools[0].isRetracted, move.axes[2].userPosition, move.axes[2].machinePosition, move.axes[3].userPosition, move.axes[3].machinePosition
```

RRF's capture. Babystepping puts X at 10.3 and Z at 5.5 after `G53 G1 X10 Z5`; `G10` lifts Z and U to 12, `G53 G1 U5` sends U to 7, and `G11` lowers Z to 10 and U to 5:

```
    3.840000 > echo move.axes[0].babystep, move.axes[0].userPosition, move.axes[0].machinePosition, move.axes[2].babystep, move.axes[2].userPosition, move.axes[2].machinePosition
    3.880000 < 0.300 13.000 10.300 0.500 4.000 5.500
    5.260000 > echo tools[0].isRetracted, move.axes[2].userPosition, move.axes[2].machinePosition, move.axes[3].userPosition, move.axes[3].machinePosition
    5.300000 < true 9.000 12.000 9.000 12.000
    5.380000 > G53 G1 U5
    5.700000 > echo move.axes[2].userPosition, move.axes[2].machinePosition, move.axes[3].userPosition, move.axes[3].machinePosition
    5.740000 < 9.000 12.000 4.000 7.000
    5.820000 > G11
    6.320000 > echo tools[0].isRetracted, move.axes[2].userPosition, move.axes[2].machinePosition, move.axes[3].userPosition, move.axes[3].machinePosition
    6.360000 < false 6.500 10.000 4.000 5.000
```

Options:

- **(a)** A `G53` move takes the hop off each axis of the tool's Z map that it names. `G11` lowers only the axes still lifted, and the filament stays retracted until `G11`.
- **(b)** A `G53` move naming any axis of the Z map takes the hop off the tool, so `G11` lowers none of the axes, including those still lifted.
- **(c)** Leave the hop in force, so `G11` lowers the axis below where `G53` sent it.

Decision: (a). [G53Tests.G53IgnoresTheZHopAndTakesItOff](../../src/SystemTests/Scenarios/Codes/Motion/G53Tests.cs#L350) pins it for a tool that hops Z alone, and [G53Tests.G53TakesTheZHopOffOnlyTheAxesItNames](../../src/SystemTests/Scenarios/Codes/Motion/G53Tests.cs#L399) for one that hops Z and U, as known gaps until DSF has firmware retraction and `G53` does it. `rrf-differences.md` lists it under this decision's number. It needs the tool to record which axes are still lifted, where `tools[].retraction.actualZHop` records one hop for all of them; once firmware retraction exists it is a small change to it, the tool transform and `G11`, and not fragile. RRF issue: [RepRapFirmware#1389](https://github.com/Duet3D/RepRapFirmware/issues/1389), with decision 32.
