# Known bugs with the existing code

Tracking known issues to keep Github issues from being spammed by issues for the experimental branches. Closed issues should not be listed here.

## DuetControlServer

### Fractional codes
- [ ] Nothing maintains `job.layer`, so `JobMonitor.UpdateLayers` never records `job.layers[]` statistics and DWC's layer chart stays empty. RepRapFirmware's PrintMonitor derives the current layer from the Z height and the layer height reported by the file info.


### Progress of a job in a loop
- [ ] `job.filePosition` lags by up to `BufferedPrintCodes` codes while a job is in a block whose conditions have to be evaluated, and stays 0 until that many have been read: `JobReader` fills its whole window, waiting for each condition, before it looks at the codes that have completed.

### A deferred code stalls the moves behind it
- [ ] Found on hardware as a stutter whenever a deferred command is sent, with `Underruns [0, 96]` on the ring to go with it. A deferred code's handler runs on its channel's `ProcessInternally` stage, and the channel submits no further moves while it runs, so the ring drains. The `Movement delay` in the same report is the scheduling horizon and is constant; it is not this.

### Simulation mode
- [ ] `M37 S1` to `S3` only record and report the mode: moves, dwells, tool changes and the codes a simulated file skips still act on the machine, `M37 S0` does not put the position and tool back, and the move and other times `M37` reports are 0. `M37Tests.AMoveWhileM37SIsSimulatingIsNotMade`.

### Object Model
- [ ] `om-default-boards` records `1`; DSF reports `true`.
- [ ] Nothing sets `state.thisInput`, so `inputs[state.thisInput]` is an error.
- [ ] `move.motionSystems[]` stays empty, so `userPosition` and `virtualEPos` are never reported. `userPosition` is to be the user position, as `move.axes[].userPosition` reports it, which deviates from RepRapFirmware: it reports `MovementState::raw.coords`, the commanded head position in machine coordinates, which is an RRF bug ([RepRapFirmware#1352](https://github.com/Duet3D/RepRapFirmware/issues/1352)) recorded in references `g53-machine-coordinates`, `g68-rotate-coordinates` and `g29-probe-on-mapped-tool-carriage`. `G92Tests.G92SetsTheMotionSystemUserPosition`, `TheMotionSystemUserPositionIsTheAxesUserPosition`, `G92ESetsTheVirtualExtruderPosition`.

### Kinematics
- [ ] Delta kinematics can't set `NumTowers` using gcode
- [ ] A hangprinter takes no `M669` parameters beyond `K`, and `M666` is refused: the anchors, the spool buildup and flex compensation, and the steps per mm RepRapFirmware works out from them, are not ported, so `move.kinematics.anchors` keeps four entries and `N` outside 3 to 8 is not refused. `M669Tests.M669HangprinterSetsTheLineMotorsStepsPerMm`, `M669ConfiguresAHangprinter`, `M669RefusesABadHangprinterParameter`.
- [ ] `M669 K7`, `K8` and `K9` select a polar machine, a rotary delta and a five-bar SCARA without their parameters: the polar and five-bar SCARA reports and model leave them out, `K8` selects the linear delta's model, and an incomplete five-bar SCARA is not refused. `M669Tests.M669ConfiguresAPolarMachine`, `M669ConfiguresARotaryDelta`, `M669ConfiguresEveryFiveBarParameter`, `M669RefusesAnIncompleteFiveBarScara`.

### Babystepping
- [ ] `M290` takes effect on the next move built; RepRapFirmware also pushes it into the moves already queued (`DDARing::PushBabyStepping`).

### Expansion boards that reset
- [ ] Nothing re-creates the input monitors of a board that has reset, and nothing fails if `expansion-reconnect.g` does not. RepRapFirmware's homing fails loudly, because it asks the board to prime each switch.
- [ ] Nothing re-creates the heaters of a board that has reset, or sends them their model, fault detection and monitors (`M950 H`, `M307`, `M570`, `M143`) again, though the object model holds all of them (`M143Tests.TheObjectModelHoldsEveryMonitorSent`). RepRapFirmware leaves this to `expansion-reconnect.g` too.

### Probing and the move transforms
- [ ] `G30` without P first moves Z to the dive height above the axis minimum (`ProbeStartHeight`) and dives from there; RepRapFirmware dives from where the head is (`ExecuteG30` goes straight to `probingAtPoint2a`). On the regression bench, where Z's minimum is −100, that is a 99 mm move down before the dive. KnownGap scenario `GeneratedMoveTransformTests.G30WithoutPDivesFromWhereTheHeadIs`.
- [ ] `G29`'s travel height and dive target are measured from Z's minimum (`ZMin + dive + trigger`, `ZMin − dive + trigger`); RepRapFirmware's grid probing measures both from Z0 (`gridProbing1`, `gridProbing3`). The two agree only when `M208` puts Z's minimum at 0.
- [ ] The lift after a tap goes to the second dive height above where the probe stopped (`stopped + DiveHeights[1]`, in `TapAsync`, for `G30` and `G29`), and there is no lift after the tap whose reading agrees with the one before. RepRapFirmware lifts after every tap, to `ZProbe::GetStartingHeight(acceptReading, g30zHeightError)` (`probingAtPoint4a`, `gridProbing4a`), measured from Z0: the first dive height plus the trigger height once the reading is accepted, and before another tap the second dive height plus the last height error plus the trigger height if the second dive height is the lower, otherwise the first.
- [ ] Loading a height map does not bring the interpreter into step, so Z keeps reading the uncorrected height; RepRapFirmware's `LoadHeightMap` ends with `ActivateHeightmap` (`GCodes.cpp:5576-5588`), which re-reads the position and brings the user position into step with `ToolOffsetInverseTransform`, and `g30-dive-with-mesh` reads Z −0.07 before its dive. KnownGap scenario `GeneratedMoveTransformTests.LoadingAHeightMapReportsZWithTheCorrectionTakenOff`.
- [ ] The generated moves keep the `RawMove` flags each site has always set, which differ from what RepRapFirmware's `MovementState::SetDefaults` (from `SetMoveBufferDefaults`) gives a special move: it clears `isCoordinated`, `usingStandardFeedrate`, `applyM220M221` and `usePressureAdvance`, where DSF's probing moves keep `IsCoordinated` and `UsingStandardFeedrate` at their default of true and the move back on resume sets `IsCoordinated`. `ApplyM220M221` and `UsePressureAdvance` default to false, as RepRapFirmware's do. None of them changes the packets of these moves in the scenarios that cover them.
- [ ] After a probing move is stopped, the engine's commanded motor positions (`DuetRT_MotionGetMotorPositions`, which `MovePlanner.ResyncFromEngine` reads) can put a drive the stopped move did not turn one microstep from where the move before left it: X reads 1599 after a travel to 1600, and 1601 after a travel back down to 1600. The builder is resynced to what is read, so the next move is planned a step off: if the read is wrong the motor is moved a step it should not be, and the scenario cannot tell that from the read being right and the next move making up a step the motor missed. The resync path is the one every stopped move takes, not one specific to probing. A likely cause, not yet confirmed, is `MotionSystem::GetMotorPositions` (`src/DuetRealtimeCore/src/Motion/MotionSystem.cpp`) reporting each drive's tracker position as of its last retired segment. Seen in `GeneratedMoveTransformTests.GridProbingWithADuplicatingToolLeavesTheToolsOtherCarriageAlone`, which allows X that step.
- [ ] `G30` does not refuse with "Insufficient axes homed for bed probing" when the kinematics' `AxesToHomeBeforeProbing` are not homed (`GCodes2.cpp` case 30). `G30Tests.G30RefusesUntilXAndYAreHomed`.
- [ ] A plain `G30` whose probe never triggers does not lift back to `GetStartingHeight` as RepRapFirmware does. `G30Tests.G30LiftsBackToTheStartHeightWhenTheProbeNeverTriggers`.
- [ ] `G30 S-1`, `S-2` and `S-3` tap up to `M558 A` times and lift after each; RepRapFirmware taps once and leaves the head where it stopped (`probingAtPoint4` goes to 7). `G30Tests.TheSParametersTapOnceAndLeaveTheHeadWhereItStopped`.
- [ ] `G30 S-2` is not implemented: it should set the selected tool's Z offset to −(stopped − trigger height), set Z in `offsetsProbed` and update the user position, and leave both alone when the probe never triggers. `G30Tests.G30S2SetsTheSelectedToolsZOffset`, `G30S2WithTheProbeNeverTriggeringLeavesTheToolOffset`.
- [ ] `G30 P` is not implemented in any form: probing at a point with the probe offset, recording a given Z, the "G32 bed probe heights" report and the `S>0` calibration errors. `G30Tests.G30PProbesAtThePointAndS1ReportsTheHeights`, `G30PWithAHeightRecordsItWithoutProbing`, `G30PWithACalibrationTheMachineCannotDoIsAnError`.
- [ ] After a board refuses `SetProbing(true)`, `G30` still sends it a second `ChangeInputMonitor` to restore the interval; RepRapFirmware sends nothing more. `G30Tests.ABoardThatRefusesToWatchTheProbeIsToldNothingMore`.
- [ ] `G30` runs only `deployprobe<K>.g` / `retractprobe<K>.g` with no fallback to `deployprobe.g` / `retractprobe.g`, runs them when the probe was deployed by `M401`, and redeploys every probe type before each tap; RepRapFirmware deploys and retracts a BLTouch around every tap and other types once. `G30Tests.G30RunsTheUnnumberedProbeMacros`, `G30LeavesAProbeDeployedByM401Alone`, `TheProbeIsDeployedAndRetractedAroundTheTapsAsItsTypeNeeds`. `GeneratedMoveTransformTests.AMacroBetweenTapsStartsFromWhereTheLiftLeftTheHead` relies on the per-tap deploy and has to change with the fix.
- [ ] A second `G30` tap measures from the original datum; in RepRapFirmware it measures from the datum the first tap set, so `H`, which the first tap ignores, moves the datum through the later taps. `G30Tests.G30TapsFromTheLiftAndMeasuresTheSecondTapFromTheNewDatum`, `G30HMovesTheDatumThroughTheLaterTaps`.
- [ ] `G30` taps that never agree within `M558 S` are averaged without "Z probe readings not consistent". `G30Tests.G30WithReadingsThatNeverAgreeUsesTheirMeanAndSaysSo`.
- [ ] With `M558 F` fast:slow, the fast tap counts as one of the `A` taps; RepRapFirmware makes an uncounted fast tap and then counted slow taps (`tapsDone` starts at −1). `G30Tests.FastThenSlowProbingTapsFastFirstAndCountsTheSlowTap`.
- [ ] `G30` with a manual probe (`M558 P0`) is refused; RepRapFirmware opens a "Manual bed probing" message box and uses the height confirmed with `M292`. `G30Tests.G30WithAManualProbeAsksTheUserForTheHeight`.

### Probe configuration (M558, G31)
- [ ] `sensors.probes[].speeds` is held in mm/s where RepRapFirmware reports mm/min, as DSF does for `travelSpeed` and `move.axes[].speed`; it should have 3 entries for type 11 (the third defaulting to the first) and 2 otherwise. `M558Tests.M558SetsProbingSpeeds`.
- [ ] A new probe has two offsets and `calibrationTemperature` 0; RepRapFirmware gives one offset per axis with offsets[Z] = −0.7, and 25 °C. `M558Tests.M558NewProbeHasOneOffsetPerAxis`, `M558NewProbeIsCalibratedAt25C`, `M851Tests.M851SetsTriggerHeightNegated`, `M851ZWritesTheOffsetOfTheAxisLetteredZ`.
- [ ] `M558 P` on an existing probe keeps its old `M558` and `G31` settings; RepRapFirmware recreates it with defaults. `M558Tests.M558RedefinitionResetsTheProbe`.
- [ ] A refused `M558 P`/`C` (missing pin, `P2`, `P5`, an output port, a board refusing the input monitor) keeps the old probe, or a probe naming a pin nothing watches; RepRapFirmware has already deleted the old probe and leaves `sensors.probes[K]` null. `M558Tests.M558TypeWithoutAPortIsRefusedAndDeletesTheProbe`, `M558ExpansionBoardRefusalsDeleteTheProbe`, `M558BoardRefusalLeavesNoProbe`.
- [ ] The `M558` report does not ask the probe's board for its pin description (`ChangeInputMonitor` action 5) or fail when the board cannot give it. `M558Tests.M558ReportQuotesTheBoardsPinDescription`, `M558ReportFailsWhenTheBoardCannotNameThePin`.
- [ ] A scanning probe (`M558 P11`) takes no initial reading (`ReadInputsRequest`) and leaves `isCalibrated`, `scanCoefficients` and `touchMode` null. `M558Tests.M558ScanningProbeTakesAnInitialReading`.
- [ ] `M558 A0` is stored as 1; RepRapFirmware only limits A from above. `M558Tests.M558StoresZeroMaxTapsAsGiven`.
- [ ] `M558 B1` does not suspend the heaters (`SetHeaterTemperature` commands 4 and 5) around the probing move. `M558Tests.M558B1SuspendsHeatersAroundTheProbingMove`.
- [ ] The load cell probe (`M558 P12`, with `V` and `U`) is not supported, and `V`/`U` on another probe type are taken as a report instead of refused. `loadCell.gramsPerCount` and `preloadWindow` have no home in the object model yet. `M558Tests.M558CreatesALoadCellProbe`, `M558RefusesLoadCellParametersForOtherProbes`.
- [ ] `G31` temperature compensation: `T` without `S` does not calibrate at the sensor's current temperature, a sensor with no reading is not waited for and warned about, an unknown sensor `H` is not warned about and its coefficients are kept, and `S` without `T` changes `calibrationTemperature`. `G31Tests.G31CoefficientWithoutSCalibratesAtTheCurrentTemperature`, `G31CoefficientAgainstASilentSensorUsesTheDefault`, `G31CoefficientForAnUnknownSensorIsIgnored`, `G31CalibrationTemperatureNeedsACoefficient`.

### Endstops (M574)
- [ ] When a board refuses an `M574` pin, or a later switch of a multi-pin endstop, the axis keeps an endstop naming the refused pin, and a handle never created is deleted; RepRapFirmware has already deleted the old endstop and leaves the axis with none. `M574Tests.BoardRefusingThePinLeavesTheAxisWithoutAnEndstop`, `RefusedReconfigurationRemovesTheOldEndstop`, `SecondSwitchRefusedGivesBackTheFirst`.
- [ ] `M574 S1` without P on an axis with no switch creates an endstop with no port instead of "Pin name needed for switch-type endstop", and `M574 X2` on an existing switch recreates its monitor instead of only changing the end. `M574Tests.SwitchWithoutAPinNeedsOneAlreadyConfigured`, `PositionWithoutAPinMovesAnExistingSwitch`, `SeveralAxesWithoutAPinAreRefusedAsAWhole`.
- [ ] `M574 P""` is accepted and leaves the axis with a switch on no port, replacing an existing switch; it should be refused with "expected a non-empty string" and change nothing. `M574Tests.EmptyPortIsRefused`, `EmptyPortLeavesAnExistingSwitchAlone`.
- [ ] A switch replaced by a stall or Z-probe endstop keeps its `port`. `M574Tests.ReplacedSwitchTakesItsPortWithIt`.
- [ ] An S2 endstop's `triggered` does not follow its probe (`ZProbeEndstop::Stopped`). `M574Tests.ZProbeEndstopReadsTriggeredFromItsProbe`.
- [ ] `M574 S0` is accepted as type `unknown` instead of refused as no longer supported, and the report names an S5 endstop "unknown" instead of "motor stall (any motor)". `M574Tests.TypeZeroIsRefused`, `ReportDescribesAnEncoderEndstopAsAStall`.
- [ ] No move stops on an extruder's bound input (`M574 E`) yet.
- [ ] A homing move does not ask the board of each remote switch to watch it first. RepRapFirmware's `SwitchEndstop::PrimeAxis` sends each one a `ChangeInputMonitorV1` with `actionDoMonitor` and a parameter of 0, takes the switch's state from the reply's extra byte, and fails the move with the board's reply if it refuses, which is how a board that reset and lost its monitors is noticed (endstops.md §13). `M119` asks no board in either stack. `ScheduleMoveEndstopTests.EachSwitchsBoardIsAskedForItsStateBeforeAHomingMove`, `ABoardRefusingToWatchItsSwitchFailsTheHomingMove`. The scripted controller answers every request with an empty success, whose extra byte of 0 would read as a released switch, so scenarios that press a switch with `InjectInputChange` before a homing move (such as `MotorAlreadyOnItsSwitchIsCommandedNoStepsWhileTheRestMove`) need it to answer with the injected state once this is implemented. The emulation bench shows the request with `scripts/emulate.py run switch-prime-axis.yaml --stack rrf`:

  ```yaml
  name: switch prime axis
  stacks: [rrf]
  boards:
    1: EXP3HC
  config: |
    M564 H0 S0
    M584 X1.0
    M92 X80
    M574 X1 S1 P"1.io0.in"
  steps:
    - code: G91
    - drive: { board: 1, port: io0.in, level: low }
    - note: M119 reads the state it holds
    - code: M119
    - note: homing move
    - drive: { board: 1, port: io0.in, level: high, afterSteps: { driver: 0, steps: 800 } }
    - code: G1 H1 X-100 F3000
      timeout: 20s
    - code: M400
    - code: echo move.axes[0].userPosition
    - release: { board: 1, port: io0.in }
  ```

  ```text
  3.200000 > M119
  3.240000 < Endstops - X: not stopped, Y: no endstop, Z: no endstop, Z probe: at min stop
  3.400000 > G1 H1 X-100 F3000
  3.400000 CAN 0->1 ChangeInputMonitorV1 {"Handle":{"All":4096,"Minor":0,"Major":0,"Type":1},"Param":0,"Action":1,"RequestId":3,"Zero":0}
  3.401010 CAN 1->0 StandardReply (response) {"Text":[],"TextString":"","RequestId":3,"ResultCode":"Ok","FragmentNumber":0,"NumWords":0,"MoreFollows":false,"Extra":0}
  3.402000 CAN 0->1 SetDriverStates {"DriversToUpdate":1,"Values":[{"Mode":2,"Zero":0,"IdlePercent":0}],"RequestId":4094,"Zero":0}
  ```

  The bench cannot show the refusal: an expansion board refuses only a handle it does not have, and the bench cannot reset a board to make it lose one. The refusal path is read from `SwitchEndstop::PrimeAxis`, which throws the reply of an `EnableHandle` that is not ok.
- [ ] On the emulation bench, `move.axes[0].machinePosition` stays at -25 after `src/DuetEmulation/Scenarios/Examples/endstop-homing.yaml` homes X with `G1 H1`, through `M400` and the steps after it, while `userPosition` is 0 and the board was told the right revert; RepRapFirmware reports 0. The system bench reports 0 for the same sequence (`EndstopRevertTests.HomingStopWithATimestampRevertsToWhereTheSwitchClosed`), so the difference is in what the emulation bench runs: the pinned local clock, or how the engine's live snapshot is read under it. Not yet investigated.

### Probe grid and bed compensation (M557, M561)
- [ ] `M557` caps the grid at 441 points; RepRapFirmware on the MB6HC allows 961. `M557Tests.M557AcceptsTheMb6hcGridPointLimit`.
- [ ] `M557` accepts a radius between 0 and 1, which should be refused. `M557Tests.M557RefusesARadiusUnderOne`.
- [ ] `move.compensation.probeGrid.radius` starts at 0; RepRapFirmware's `GridDefinition()` starts it at −1. `M557Tests.ProbeGridStartsUndefined`.
- [ ] `M561` does not recompute the user position (`GCodes::ClearBedMapping`), so Z keeps reading the corrected height after the map is cleared. `M561Tests.M561KeepsTheHeadWhereItIs`, `M561RemovesTheMapFromTheUserPosition`.

### Heater monitors (M143)
- [ ] `M143` without H is refused for the missing heater number instead of configuring heater 1, and a bare `M143` with no heater 1 does not name heater 1. `M143Tests.M143WithoutHConfiguresHeater1`, `M143WithoutHAndNoHeater1IsRefused`.
- [ ] `M143` with T, A or C but no S reports the monitors instead of setting the monitor with the limit it has, so `M143 H<n> P<m> C-1` does not disable a monitor. `M143Tests.M143WithoutSSetsTheMonitorWithItsLimit`.
- [ ] `M143 H<n> P<m>` reports every monitor instead of monitor m alone. `M143Tests.M143WithPReportsThatMonitor`.
- [ ] `M143` does not refuse P past the last monitor (it adds a fourth monitor to `heat.heaters[].monitors` and sends `NumMonitors` 4), T of `MaxSensors` or more (T200 is sent as sensor -56), or a limit at or below -10C or at or above 2000C ("Invalid temperature limit"), and an A or C outside its set is refused after S and T have been written to the monitor. `M143Tests.M143RefusesAMonitorIndexOutOfRange`, `M143RefusesASensorNumberOutOfRange`, `M143RefusesALimitOutOfRange`, `M143RefusesAnActionOrConditionOutsideTheSet`.
- [ ] A monitor that the heater's board refuses, or does not answer for, is still recorded in `heat.heaters[].monitors` and `max`/`min`. `M143Tests.ARefusedMonitorIsNotRecorded`, `AMonitorTheBoardDoesNotAnswerForIsNotRecorded`.

### Events
- [ ] `M957` without `B`, or with `B0`, is refused with "CAN address out of range"; RepRapFirmware raises the event on the main board (`GCodes::RaiseEvent` takes `CanInterface::GetCanAddress()`). `M957Tests.M957WithoutBRaisesTheEventOnTheMainBoard`.

### Sensors (M308)
- [ ] `M308` does not record an ADS131 sensor's reading range (`B`, `C`), or the ADC correction a board measures for `L999` or `H999`, in the object model. `M308Tests.M308RecordsTheAds131ReadingRange`, `M308RecordsAMeasuredAdcCorrection`.
- [ ] `M308 Y"current-loop"` is still accepted and sent to the board; the type is deprecated and should be refused with no sensor created (rrf-differences.md section 1). `M308Tests.M308RefusesTheCurrentLoopSensor`.

## DuetWebServer

### The HTTP API stayed dead after a deploy, once
- [ ] After `scripts/deploy.py -H <pi> dsf --build --start-services`: DuetControlServer came up and ran config.g normally, `systemctl is-active duetwebserver` said active, and every request to it was refused at the socket. `systemctl restart duetwebserver` fixed it. The cause is not known.

## DuetCANMaster

### A stuck CAN transmit buffer stalls the SPI link
- [ ] `CanInterface::SendCanRequest` sends inline, and `CanDevice::SendMessage` blocks in
  `IsSpaceAvailable` for up to `UsualSendTimeout` (200ms) when the transmit buffer is still occupied.
  It runs on the SBC task, which is the lowest priority of the lot and is also the SPI exchange loop,
  so a bus where nothing acknowledges surfaces on the DCS side as link timeouts rather than as CAN
  errors. RepRapFirmware blocks for the same 200ms but on Main, which carries no link.

  Left as it is for now. The fix, if it is wanted, is to hand SBC-originated requests to the existing
  `CanSenderTask` rather than sending them inline: the outcome is already reported asynchronously
  through `ReportCanMessageSent`, so nothing else would have to move.

## RepRapFirmware (upstream)

### An MB6HC in expansion mode never re-announces itself, so it disappears from `boards[]`
- [ ] `CanInterface::mainBoardAcknowledgedAnnounce` is a one-way latch in RepRapFirmware: set once by
  `MainBoardAcknowledgedAnnounce()` and never cleared. Duet3Expansion clears it in
  `UpdateSyncLockState` when time sync is regained after a loss, which is what makes a board announce
  again after the main board restarts. RepRapFirmware in expansion mode has no equivalent at all - no
  `syncLockLost`, no sync-loss timeout, no heater shutdown - so once acknowledged it is silent for the
  rest of its uptime. Restart DuetCANMaster and that board's `boards[]` entry has a CAN address and
  live readings and no identity until it is reset.

  Nothing on this side can recover it: the board will not speak, DuetCANMaster has nothing to replay,
  and the protocol has no way to ask. To be reported upstream; `M999 B<n>` is the workaround.

## Duet3Expansion

### Pressure Advance Race
- [ ] ExtruderShaper::SetParameters writes five members non-atomically while the Move task may be reading them.
