# Where DSF deliberately differs from RepRapFirmware

DSF's machine control is a port of RepRapFirmware. This lists only the places where DSF is meant to behave differently.

---

## 1. Architecture

- All drivers, heaters, fans, sensors and ports are on CAN expansion boards. Board 0 runs DuetCANMaster and has none. [BoardIdentityTests.TheControllerDrivesNoMotorHeaterOrDisplay](../../SystemTests/Scenarios/Behaviour/Link/BoardIdentityTests.cs), [M569Tests.M569OnTheMainBoardIsRefused](../../SystemTests/Scenarios/Codes/Drivers/M569Tests.cs), [M308Tests.M308RefusesASensorPortOnBoardZero](../../SystemTests/Scenarios/Codes/Heat/M308Tests.cs)
- A port has to name an expansion board: `io1.in` and `0.io1.in` are refused. [M574Tests.PortWithoutAnExpansionBoardIsRefused](../../SystemTests/Scenarios/Codes/Probes/M574Tests.cs), [M950SpindleTests.ASpindlePortOnBoardZeroIsRefused](../../SystemTests/Scenarios/Codes/Spindles/M950SpindleTests.cs)
- Not supported: `M954` (DSF is always the main board), `M576` (there is no DSF to RepRapFirmware SPI link), IOBits (`M670`) and main board stall detection. `M950 D` is refused, as RepRapFirmware refuses it in SBC mode. [M954Tests.M954IsNotSupported](../../SystemTests/Scenarios/Codes/CanBus/M954Tests.cs), [M576Tests.M576IsNotSupported](../../SystemTests/Scenarios/Codes/General/M576Tests.cs), [M670Tests.M670IsNotSupported](../../SystemTests/Scenarios/Codes/Ports/M670Tests.cs), [M915Tests.M915RefusesADriverOnBoard0](../../SystemTests/Scenarios/Codes/Drivers/M915Tests.cs), [M950PortTests.M950DIsRefusedOnAnSbc](../../SystemTests/Scenarios/Codes/Ports/M950PortTests.cs)
- The `current-loop` sensor type is deprecated and not supported: `M308 Y"current-loop"` is refused and creates no sensor. [M308Tests.M308RefusesTheCurrentLoopSensor](../../SystemTests/Scenarios/Codes/Heat/M308Tests.cs)
- There is currently no second CAN bus, so a Hangprinter cannot use ODrives: `M569.3` and `M569.8` are not supported, and `M569.4` drives only the closed loop drivers of expansion boards. [M569Point3Tests.M569Point3IsNotSupported](../../SystemTests/Scenarios/Codes/Drivers/M569Point3Tests.cs), [M569Point8Tests.M569Point8IsNotSupported](../../SystemTests/Scenarios/Codes/Drivers/M569Point8Tests.cs), [M569Point4Tests.M569Point4CommandsATorque](../../SystemTests/Scenarios/Codes/Drivers/M569Point4Tests.cs), [M569Point4Tests.M569Point4OnABoardWithoutClosedLoopIsRefused](../../SystemTests/Scenarios/Codes/Drivers/M569Point4Tests.cs)
- `M950 R` takes its ports on an expansion board, where RepRapFirmware requires the main board. Each port is created as an output, numbered down from the top of `state.gpOut[]`, and the board in front of the first port applies to the others. A later port that names another board is refused. [M950SpindleTests.M950RConfiguresAndReportsASpindle](../../SystemTests/Scenarios/Codes/Spindles/M950SpindleTests.cs), [M950SpindleTests.TheFirstPortsBoardAppliesToTheOthers](../../SystemTests/Scenarios/Codes/Spindles/M950SpindleTests.cs), [M950SpindleTests.ASpindlePortOnAnotherBoardIsRefused](../../SystemTests/Scenarios/Codes/Spindles/M950SpindleTests.cs)
- `boards[0]` describes DuetCANMaster: `maxMotors` and `maxHeaters` are 0, `supportsDirectDisplay` is false, `timeout` is null, `firmwareFileName` is `DuetCANMaster_<board>.bin`, and `state` is the state of the link to it. [BoardIdentityTests.TheControllerDrivesNoMotorHeaterOrDisplay](../../SystemTests/Scenarios/Behaviour/Link/BoardIdentityTests.cs), [BoardIdentityTests.EachBoardReportsOnlyTheFieldsItsKindHas](../../SystemTests/Scenarios/Behaviour/Link/BoardIdentityTests.cs), [BoardIdentityTests.TheControllerStateFollowsTheLink](../../SystemTests/Scenarios/Behaviour/Link/BoardIdentityTests.cs), [MainBoardTests.TheObjectModelHasTheMainBoard](../../EmulationTests/Dsf/MainBoardTests.cs)
- The SBC's network belongs to DuetPiManagementPlugin, which answers `M552`, `M553`, `M554`, `M587`, `M588` and `M589`. Without it they reply `reserved - requires DuetPiManagementPlugin`. [M552Tests.M552IsLeftToTheManagementPlugin](../../SystemTests/Scenarios/Codes/General/M552Tests.cs), [M552Tests.TheOtherNetworkCodesAreLeftToTheManagementPlugin](../../SystemTests/Scenarios/Codes/General/M552Tests.cs)
- The machine name is the Linux hostname. DuetPiManagementPlugin changes the hostname for `M550 P`; without it, `M550 P` takes only a name with the same letters and digits as the hostname. [M550Tests.TheMachineNameIsTheHostname](../../SystemTests/Scenarios/Codes/General/M550Tests.cs), [M550Tests.M550TakesANameThatSpellsTheHostname](../../SystemTests/Scenarios/Codes/General/M550Tests.cs)

## 2. Endstops and probes

[Endstops](endstops.md) describes the path in full.

- DuetCANMaster decides that an endstop stops a move, and DuetControlServer corrects the position from the time the switch fired. [ScheduleMoveEndstopTests.HomingMoveIsFlaggedAndTellsEachDriveWhichSwitchStopsIt](../../SystemTests/Scenarios/Behaviour/Moves/ScheduleMoveEndstopTests.cs), [ScheduleMoveEndstopTests.AMoveStoppedByASwitchEndsWhereTheSwitchFired](../../SystemTests/Scenarios/Behaviour/Moves/ScheduleMoveEndstopTests.cs)
- A switch reports every change, where RepRapFirmware limits it to one report in 30 ms.

### 2.1 Homing several axes in one move

- Axes whose drives are coupled stop together, and separate groups stop separately: `G1 H1 X100 U100` on a CoreXYUV homes both pairs. RepRapFirmware stops every drive at the first switch. [EndstopArmingTests.TwoIndependentlyCoupledAxesAreHomedTogether](../../UnitTests/Motion/EndstopArmingTests.cs)
- Axes that share a drive cannot be homed in the same move. [EndstopArmingTests.TwoAxesSharingADriveCannotBeHomedTogether](../../UnitTests/Motion/EndstopArmingTests.cs), [EndstopArmingTests.TwoAxesOfTheSameCouplingCannotBeHomedTogether](../../UnitTests/Motion/EndstopArmingTests.cs)

### 2.2 Motor stall probe

- `M558 P10` works with drivers on expansion boards, where RepRapFirmware's never triggers. [EndstopPlannerTests.AStallProbeWatchesEveryDriverThatMovesZ](../../UnitTests/Motion/EndstopPlannerTests.cs)

### 2.3 Endstop state and reports

- `M119` and homing use the state the boards report as it changes. No board is asked before a homing move. [M119Tests.EndstopTriggerIsLiveInTheModelAndM119](../../SystemTests/Scenarios/Codes/Probes/M119Tests.cs), [M119Tests.M119AsksNoBoard](../../SystemTests/Scenarios/Codes/Probes/M119Tests.cs), [ScheduleMoveEndstopTests.NoBoardIsAskedBeforeAHomingMove](../../SystemTests/Scenarios/Behaviour/Moves/ScheduleMoveEndstopTests.cs)
- `M574` reports a switch from the port it was given, without asking its board. [M574Tests.ReportListsEveryAxisWithoutAskingTheBoards](../../SystemTests/Scenarios/Codes/Probes/M574Tests.cs)
- `M574` on an existing endstop recreates its monitor without deleting it first. [M574Tests.MovingASwitchToAnotherPinReplacesItsMonitor](../../SystemTests/Scenarios/Codes/Probes/M574Tests.cs)
- `M574` with an axis set to 0 removes that axis' endstop and frees its pins even when `P` is given. RepRapFirmware creates a switch at no position that claims the pin. [M574Tests.PositionZeroWithAPortStillRemovesTheEndstop](../../SystemTests/Scenarios/Codes/Probes/M574Tests.cs)
- `M574` with `P"nil"` or `P"<board>.nil"` removes the axis' endstop and frees its pins, as position 0 does and as `nil` deletes in `M950` and `M308`. RepRapFirmware creates a switch endstop with no pin, which never triggers, for `P"nil"`, and the expansion board refuses `P"<board>.nil"`. [M574Tests.NilPortRemovesTheEndstop](../../SystemTests/Scenarios/Codes/Probes/M574Tests.cs)
- An endstop whose board answers the creation of its monitor with a warning is kept, and the warning is the reply. RepRapFirmware drops the endstop while the board goes on watching the pin. [M574Tests.BoardWarningOnCreateIsReportedAndTheEndstopKept](../../SystemTests/Scenarios/Codes/Probes/M574Tests.cs)

### 2.4 Probe report rate

- A probe's board reports it every 25 ms, and every 2 ms only while a move may stop on it, including a homing move that uses it as an endstop. RepRapFirmware starts at 2 ms and slows down after the first probing move. [M558Tests.M558CreatesInputMonitorOnTheBoard](../../SystemTests/Scenarios/Codes/Probes/M558Tests.cs), [G30Tests.G30SetsZToTheTriggerHeightWhereTheProbeStopped](../../SystemTests/Scenarios/Codes/Probes/G30Tests.cs), [ScheduleMoveEndstopTests.HomingOnAProbeHasItsBoardReportQuickly](../../SystemTests/Scenarios/Behaviour/Moves/ScheduleMoveEndstopTests.cs)

## 3. The object model has to be able to recreate the machine

Every setting is in the object model, even when the board is what acts on it. RepRapFirmware does not report these:

- Ports: `fans[].port`, `spindles[].port`, `state.gpOut[].port`, `sensors.gpIn[].port`, `sensors.endstops[].port`, `sensors.probes[].port` and `heat.heaters[].port`. [M950FanTests.M950CreatesFanWithRrfDefaults](../../SystemTests/Scenarios/Codes/Fans/M950FanTests.cs), [M950SpindleTests.NewPortsReplaceTheOldOnesAndKeepTheSettings](../../SystemTests/Scenarios/Codes/Spindles/M950SpindleTests.cs), [M950PortTests.M950CreatesGpOutPortWithDefaultFrequency](../../SystemTests/Scenarios/Codes/Ports/M950PortTests.cs), [M950InputTests.M950JWatchesThePinOnItsBoard](../../SystemTests/Scenarios/Codes/Ports/M950InputTests.cs), [M574Tests.M574ConfiguresLowEndSwitchEndstop](../../SystemTests/Scenarios/Codes/Probes/M574Tests.cs), [M558Tests.M558ConfiguresProbeInObjectModel](../../SystemTests/Scenarios/Codes/Probes/M558Tests.cs), [M950HeaterTests.M950CreatesHeaterBoundToSensor](../../SystemTests/Scenarios/Codes/Heat/M950HeaterTests.cs)
- Outputs and heaters: `state.gpOut[].servo`, `ledStrips[].frequency`, `heat.heaters[].frequency` and `.ambientSensor`. [M950PortTests.TheObjectModelRecordsWhetherAnOutputIsAServo](../../SystemTests/Scenarios/Codes/Ports/M950PortTests.cs), [M950LedStripTests.M950ECreatesANeoPixelStrip](../../SystemTests/Scenarios/Codes/LedStrips/M950LedStripTests.cs), [M950HeaterTests.M950QSetsTheHeaterFrequency](../../SystemTests/Scenarios/Codes/Heat/M950HeaterTests.cs), [M950HeaterTests.M950BSetsTheAmbientSensor](../../SystemTests/Scenarios/Codes/Heat/M950HeaterTests.cs)
- Sensors: `sensors.probes[].sensor`, and the rest of `M308` for an expansion board's sensor. [G31Tests.G31SetsTemperatureCompensation](../../SystemTests/Scenarios/Codes/Probes/G31Tests.cs), [M308Tests.M308SendsAThermistorToItsBoardAndRecordsIt](../../SystemTests/Scenarios/Codes/Heat/M308Tests.cs), [M308Tests.M308LinearAnalogRecordsItsRange](../../SystemTests/Scenarios/Codes/Heat/M308Tests.cs), [M308Tests.M308RecordsTheThermopileSettings](../../SystemTests/Scenarios/Codes/Heat/M308Tests.cs), [M308Tests.M308SendsTheSpiSensorParameters](../../SystemTests/Scenarios/Codes/Heat/M308Tests.cs), [M308Tests.M308RecordsTheAds131ReadingRange](../../SystemTests/Scenarios/Codes/Heat/M308Tests.cs), [M308Tests.M308RecordsAMeasuredAdcCorrection](../../SystemTests/Scenarios/Codes/Heat/M308Tests.cs)
- Drivers: `boards[].drivers[].config`, with its `stallDetection`, `chopperControl`, `closedLoop`, `brake` and `waveformCorrection`. [M915Tests.M915PConfiguresOneDriver](../../SystemTests/Scenarios/Codes/Drivers/M915Tests.cs), [M569Tests.M569CSetsTheChopperControlRegister](../../SystemTests/Scenarios/Codes/Drivers/M569Tests.cs), [M569Point1Tests.M569Point1ConfiguresClosedLoopControl](../../SystemTests/Scenarios/Codes/Drivers/M569Point1Tests.cs), [M569Point7Tests.M569Point7BindsTheBrakePort](../../SystemTests/Scenarios/Codes/Drivers/M569Point7Tests.cs), [M569Point2Tests.M569Point2CorrectsTheWaveform](../../SystemTests/Scenarios/Codes/Drivers/M569Point2Tests.cs)
- Drives: `move.axes[].phaseStepKv`, `.phaseStepKa`, `.rotational` and `.continuousRotation`, `move.extruders[].phaseStepKv`, `.phaseStepKa` and `.endstopInput`, and `move.jerkPolicy`. [M970Tests.TheFeedforwardGainsAreRecordedInTheObjectModel](../../SystemTests/Scenarios/Codes/Drivers/M970Tests.cs), [M584Tests.M584RAndSSayWhatKindOfAxisIsCreated](../../SystemTests/Scenarios/Codes/Drivers/M584Tests.cs), [M574Tests.FilamentEndstopBindsAnInputToAnExtruder](../../SystemTests/Scenarios/Codes/Probes/M574Tests.cs), [M205M566Tests.M566PSetsTheJerkPolicy](../../SystemTests/Scenarios/Codes/Motion/M205M566Tests.cs)
- Heat: `heat.coldExtrusionAllowed`, `.minExtrusionTemperature` and `.minRetractionTemperature`. [M302Tests.TheObjectModelRecordsTheWholeInterlock](../../SystemTests/Scenarios/Codes/Heat/M302Tests.cs)
- Kinematics: the parameters of a rotary delta and a five-bar SCARA. [M669Tests.M669ConfiguresARotaryDelta](../../SystemTests/Scenarios/Codes/Kinematics/M669Tests.cs), [M669Tests.M669ConfiguresEveryFiveBarParameter](../../SystemTests/Scenarios/Codes/Kinematics/M669Tests.cs)

These are reported differently:

- `sensors.analog[].type` of an expansion board's sensor is its own type, where RepRapFirmware reports `remote`, and `offsetAdj` and `slopeAdj` are what `M308` set, where RepRapFirmware reports 0. [M308Tests.M308SendsTheReducedTypeNameAndRecordsTheType](../../SystemTests/Scenarios/Codes/Heat/M308Tests.cs), [M308Tests.M308SendsAndRecordsTheReadingAdjustments](../../SystemTests/Scenarios/Codes/Heat/M308Tests.cs)
- `ledStrips[].pin` is kept by an `M950 E` that changes or reports the strip, where RepRapFirmware empties it. [M950LedStripTests.ChangingOrReportingAStripKeepsItsPin](../../SystemTests/Scenarios/Codes/LedStrips/M950LedStripTests.cs)
- `heat.heaters[].monitors[].limit` and `.action` of a disabled monitor are the ones it keeps for the next `M143`, where RepRapFirmware reports null. [M143Tests.ADisabledMonitorKeepsItsSettingsInTheObjectModel](../../SystemTests/Scenarios/Codes/Heat/M143Tests.cs)
- `move.compensation.probeGrid` is exact, where RepRapFirmware rounds to one decimal place. [M557Tests.M557DerivesTheSpacingFromPointCounts](../../SystemTests/Scenarios/Codes/Compensation/M557Tests.cs)
- `move.kinematics.anchors` of a hangprinter has one entry per anchor, where RepRapFirmware always has eight. [M669Tests.M669ConfiguresAHangprinter](../../SystemTests/Scenarios/Codes/Kinematics/M669Tests.cs)
- `move.kinematics.ttSpeedMax` and `.ttAccMax` of a polar machine are in degrees, where RepRapFirmware uses internal units. [M669Tests.M669ConfiguresAPolarMachine](../../SystemTests/Scenarios/Codes/Kinematics/M669Tests.cs)

### 3.1 What DSF refuses and RepRapFirmware accepts

- `M584` naming a driver that another drive uses. [M584Tests.M584MapsCreatesAndReleasesAxes](../../SystemTests/Scenarios/Codes/Drivers/M584Tests.cs), [M584Tests.M584RefusesAnAxisAndAnExtruderOnOneDriver](../../SystemTests/Scenarios/Codes/Drivers/M584Tests.cs)
- `M584` naming a driver its board does not have, for an axis or an extruder. RepRapFirmware drops an axis' driver and does not check an extruder's. [M584Tests.M584RefusesADriverTheBoardDoesNotHave](../../SystemTests/Scenarios/Codes/Drivers/M584Tests.cs)
- `M584` with too many drivers for one drive, or more axes or drives than the machine can have. Nothing of the code is applied. [M584Tests.M584RefusesTooManyDrivers](../../SystemTests/Scenarios/Codes/Drivers/M584Tests.cs), [M584Tests.M584RefusesMoreAxesThanTheMachineCanHave](../../SystemTests/Scenarios/Codes/Drivers/M584Tests.cs)
- `M584` and `M915 P` with a driver numbered 16 or more, which no board can have. RepRapFirmware's `M584` keeps it until a move fails, and its `M915` sends the board no driver. [M584Tests.M584RefusesADriverNumberNoBoardCanHave](../../SystemTests/Scenarios/Codes/Drivers/M584Tests.cs), [M915Tests.M915RefusesADriverNumberNoBoardCanHave](../../SystemTests/Scenarios/Codes/Drivers/M915Tests.cs)
- `M574` with more switches than an axis may have drivers. [M574Tests.MoreSwitchesThanAnAxisCanHaveAreRefused](../../SystemTests/Scenarios/Codes/Probes/M574Tests.cs)
- `M669 N` outside 3 to 8 on a hangprinter. [M669Tests.M669RefusesABadHangprinterParameter](../../SystemTests/Scenarios/Codes/Kinematics/M669Tests.cs)
- Any bad parameter of `M669`. Nothing of the code is applied, where RepRapFirmware may already have selected the geometry. [M669Tests.M669RefusedWithAGeometryKeepsTheOldOne](../../SystemTests/Scenarios/Codes/Kinematics/M669Tests.cs), [M669Tests.M669RefusesAnIncompleteFiveBarScara](../../SystemTests/Scenarios/Codes/Kinematics/M669Tests.cs)
- `M572 D` and `M915 E` with an extruder that does not exist. Nothing of the code is applied. [M572Tests.M572RefusesAMalformedCode](../../SystemTests/Scenarios/Codes/Motion/M572Tests.cs), [M915Tests.M915RefusesAnExtruderThatDoesNotExist](../../SystemTests/Scenarios/Codes/Drivers/M915Tests.cs)
- A negative value for an extruder in `M92`, `M201`, `M203`, `M205`, `M350`, `M566`, `M906`, `M913` or `M917`. [M92Tests.M92RefusesANegativeExtruderValue](../../SystemTests/Scenarios/Codes/Drivers/M92Tests.cs), [M201Tests.M201RefusesANegativeExtruderValue](../../SystemTests/Scenarios/Codes/Motion/M201Tests.cs), [M203Tests.M203RefusesANegativeExtruderValue](../../SystemTests/Scenarios/Codes/Motion/M203Tests.cs), [M205M566Tests.M205RefusesANegativeExtruderValue](../../SystemTests/Scenarios/Codes/Motion/M205M566Tests.cs), [M350Tests.M350RefusesANegativeExtruderValue](../../SystemTests/Scenarios/Codes/Drivers/M350Tests.cs), [M205M566Tests.M566RefusesANegativeExtruderJerk](../../SystemTests/Scenarios/Codes/Motion/M205M566Tests.cs), [M906Tests.M906RefusesAnOutOfRangeValue](../../SystemTests/Scenarios/Codes/Drivers/M906Tests.cs), [M913Tests.M913RefusesANegativePercentage](../../SystemTests/Scenarios/Codes/Drivers/M913Tests.cs), [M917Tests.M917RefusesANegativeExtruderValue](../../SystemTests/Scenarios/Codes/Drivers/M917Tests.cs)
- `M20 S`, `M39 S` and `M581.1 R` with a value that selects nothing. RepRapFirmware lists or reports as text, or keeps a trigger that never fires. [M20Tests.M20RefusesAnSThatNamesNoFormat](../../SystemTests/Scenarios/Codes/Files/M20Tests.cs), [M39Tests.M39RefusesAnSThatNamesNoFormat](../../SystemTests/Scenarios/Codes/Files/M39Tests.cs), [M581Tests.M581Dot1RefusesAnRThatNamesNoCondition](../../SystemTests/Scenarios/Codes/General/M581Tests.cs)

DSF accepts one thing RepRapFirmware does not: `M584 X` with no driver releases the drivers of X. The axis stays. [M584Tests.M584XWithNoDriverReleasesItsDrivers](../../SystemTests/Scenarios/Codes/Drivers/M584Tests.cs)

## 4. Events

- `controller_disconnect` and `controller_reconnect` are raised when the link to DuetCANMaster drops and returns. They run `controller-disconnect.g` and `controller-reconnect.g`, and are numbered 128 and 129. [ConnectionTests.ReconnectMacroReplacesTheDefaultRecovery](../../SystemTests/Scenarios/Behaviour/Link/ConnectionTests.cs), [ConnectionTests.WarmControllerResetReconnectsWithoutTheLinkDropping](../../SystemTests/Scenarios/Behaviour/Link/ConnectionTests.cs), [EventQueueTests.EveryEventTypeNamesItsMacro](../../UnitTests/Machine/EventQueueTests.cs), [EventQueueTests.TheControllerEventsAreNumbered128And129](../../UnitTests/Machine/EventQueueTests.cs)
- The default action of `controller_reconnect` is to run `config.g`. The default action of `controller_disconnect` is to log it. [ConnectionTests.ControllerRebootReconnectsAndRunsConfigAgain](../../SystemTests/Scenarios/Behaviour/Link/ConnectionTests.cs), [M957Tests.ControllerDisconnectWithoutAMacroIsLogged](../../SystemTests/Scenarios/Codes/General/M957Tests.cs)
- `M957` may raise either. It does not touch the link. [M957Tests.M957RaisesALinkEventWithoutTouchingTheLink](../../SystemTests/Scenarios/Codes/General/M957Tests.cs)
- At most 64 events are queued. The one with the lowest priority is dropped with a warning. [EventQueueTests.TheLeastUrgentIsDroppedWhenFull](../../UnitTests/Machine/EventQueueTests.cs), [EventQueueTests.AnEventDroppedWhenFullIsAWarning](../../UnitTests/Machine/EventQueueTests.cs)

## 5. Interpreter and move path

- `config-override.g` (`M501`) and `dsf-config.g` keep the interpreter state they finish with, as `config.g` does. [MacroStateTests.ConfigRetainsInterpreterState](../../SystemTests/Scenarios/Behaviour/Interpreter/MacroStateTests.cs)
- `G10 L2` and `G10 L20` take a rotary axis' origin in degrees under `G20`. [G10Tests.G10L2FollowsTheDistanceUnits](../../SystemTests/Scenarios/Codes/Tools/G10Tests.cs), [G10Tests.G10L20FollowsTheDistanceUnits](../../SystemTests/Scenarios/Codes/Tools/G10Tests.cs)
- `G10 P` and `G10 L1` take a linear axis' tool offset in inches under `G20`, as `G10 L2` takes a workplace origin. RepRapFirmware takes tool offsets in mm whatever `G20` says. [G10Tests.G10ToolOffsetsFollowTheDistanceUnits](../../SystemTests/Scenarios/Codes/Tools/G10Tests.cs)
- `G10` does not set tool temperatures, which RepRapFirmware deprecates in favour of `M568`. A `G10` with `R` or `S` is refused and changes nothing, and `G10 P` reports the offsets only. [G10Tests.G10WithTemperaturesIsRefused](../../SystemTests/Scenarios/Codes/Tools/G10Tests.cs), [G10Tests.G10ReportsTheOffsets](../../SystemTests/Scenarios/Codes/Tools/G10Tests.cs)
- A faulted heater on an expansion board blocks extrusion. [ColdExtrusionInterlockTests.AHeaterFaultStopsTheToolHoweverHotItIs](../../UnitTests/Heaters/ColdExtrusionInterlockTests.cs)

### 5.1 There are no default axes, so X, Y and Z are found by letter

- `move.axes[]` is empty until `M584` creates an axis, and X, Y and Z may be anywhere in it or absent. [M584Tests.TheMachineStartsWithNoAxes](../../SystemTests/Scenarios/Codes/Drivers/M584Tests.cs), [AxisLetterOrderTests.EachLetterMovesTheDriverItIsMappedTo](../../SystemTests/Scenarios/Behaviour/Moves/AxisLetterOrderTests.cs), [AxisLetterOrderTests.WithoutZACartesianMachineStillMoves](../../SystemTests/Scenarios/Behaviour/Moves/AxisLetterOrderTests.cs)
- Kinematics take their axes by letter, where RepRapFirmware takes them by position:
  - CoreXY, MarkForged, SCARA, five-bar SCARA and polar: X and Y. A SCARA's crosstalk acts on Z if there is one. [AxisOrderTests.PermutedAxesGiveTheSameMotorPositions](../../UnitTests/Motion/AxisOrderTests.cs), [AxisOrderTests.ANamedMatrixIsRepRapFirmwaresWhereverItsAxesAre](../../UnitTests/Motion/AxisOrderTests.cs), [AxisLetterOrderTests.CoreXYCouplesTheAxesLetteredXAndY](../../SystemTests/Scenarios/Behaviour/Moves/AxisLetterOrderTests.cs), [AxisLetterOrderTests.WithoutZAScaraStillMovesItsArms](../../SystemTests/Scenarios/Behaviour/Moves/AxisLetterOrderTests.cs)
  - CoreXZ: X and Z. [AxisOrderTests.ANamedMatrixIsRepRapFirmwaresWhereverItsAxesAre](../../UnitTests/Motion/AxisOrderTests.cs), [AxisOrderTests.OnlyTheLettersAGeometryNeedsHaveToExist](../../UnitTests/Motion/AxisOrderTests.cs)
  - CoreXYU and CoreXYUV: X, Y, U and V. [AxisOrderTests.ANamedMatrixIsRepRapFirmwaresWhereverItsAxesAre](../../UnitTests/Motion/AxisOrderTests.cs), [AxisLetterOrderTests.CoreXYUDrivesTheMotorsOfItsLettersWhereverTheAxesAre](../../SystemTests/Scenarios/Behaviour/Moves/AxisLetterOrderTests.cs)
  - Linear delta: X, Y and Z, then U, V and W for more towers. [AxisOrderTests.ADeltasFurtherTowersAreTheAxesLetteredUVAndW](../../UnitTests/Motion/AxisOrderTests.cs), [AxisLetterOrderTests.ADeltaMovesTheSameWhicheverOrderItsTowersWereCreatedIn](../../SystemTests/Scenarios/Behaviour/Moves/AxisLetterOrderTests.cs)
  - Rotary delta: X, Y and Z. [AxisOrderTests.PermutedAxesGiveTheSameMotorPositions](../../UnitTests/Motion/AxisOrderTests.cs)
  - Hangprinter: X, Y and Z, then U, V, W, A and B for more anchors. [AxisOrderTests.PermutedAxesGiveTheSameMotorPositions](../../UnitTests/Motion/AxisOrderTests.cs), [AxisOrderTests.AHangprintersFurtherAnchorsAreTheAxesLetteredUVWAAndB](../../UnitTests/Motion/AxisOrderTests.cs)
- `M669`, `M665` and `M666` are refused if an axis the geometry needs does not exist, so `M584` comes first. [AxisOrderTests.SelectingAGeometryWithoutItsAxesIsRefused](../../UnitTests/Motion/AxisOrderTests.cs), [AxisOrderTests.ConfiguringAGeometryWithoutItsAxesIsRefused](../../UnitTests/Motion/AxisOrderTests.cs), [AxisLetterOrderTests.M669RefusesAGeometryWhoseAxesTheMachineDoesNotHave](../../SystemTests/Scenarios/Behaviour/Moves/AxisLetterOrderTests.cs)
- Core matrices: a row for an axis the machine does not have is refused, where RepRapFirmware ignores it. A matrix that cannot be inverted is refused, where RepRapFirmware reports it and carries on. [AxisLetterOrderTests.M669RefusesARowForAnAxisTheMachineDoesNotHave](../../SystemTests/Scenarios/Behaviour/Moves/AxisLetterOrderTests.cs), [AxisLetterOrderTests.M669RefusesAMatrixItCannotInvert](../../SystemTests/Scenarios/Behaviour/Moves/AxisLetterOrderTests.cs)
- `M290 S` is an error on a machine without Z. [AxisLetterOrderTests.WithoutZM290SIsAnError](../../SystemTests/Scenarios/Behaviour/Moves/AxisLetterOrderTests.cs)
- `M851 Z` writes the offset of the axis lettered Z, where RepRapFirmware writes axis 2. [M851Tests.M851ZWritesTheOffsetOfTheAxisLetteredZ](../../SystemTests/Scenarios/Codes/Probes/M851Tests.cs)
- `M584 P` hides the axes created last. [M584Tests.M584PHidesTheAxesCreatedLast](../../SystemTests/Scenarios/Codes/Drivers/M584Tests.cs)
- `M584 E` with fewer drivers than there are extruders deletes the extruders past the end of the list, with their settings. One created again by a later `M584 E` starts from the defaults, where RepRapFirmware gives it back the settings it had. [M584Tests.M584MapsTheExtrudersAndTheirCountFollowsTheList](../../SystemTests/Scenarios/Codes/Drivers/M584Tests.cs), [M584Tests.M584RecreatesADeletedExtruderFromTheDefaults](../../SystemTests/Scenarios/Codes/Drivers/M584Tests.cs)
- `M569 P` takes as many drivers as there can be axes, where RepRapFirmware takes as many as there are visible axes. [M569Point4Tests.M569Point4TakesMoreDriversThanThereAreVisibleAxes](../../SystemTests/Scenarios/Codes/Drivers/M569Point4Tests.cs)

### 5.2 Probing moves and skew

- `G30` applies the skew correction to its dive, as `G29` does. [GeneratedMoveTransformTests.AProbeDiveCarriesTheSkewCorrectionAndTheHeadStaysWhereItReads](../../SystemTests/Scenarios/Behaviour/Moves/GeneratedMoveTransformTests.cs)
- After a probing move the position is read back with no tool axis map, as the move was made. [MoveInterpreterTests.TheInterpreterFollowsWhereAGeneratedMoveStoppedIntoTheToolsCoordinates](../../UnitTests/Motion/MoveInterpreterTests.cs), [MoveInterpreterTests.AnAxisTheToolMapsAwayFromStaysWhereTheMachineIs](../../UnitTests/Motion/MoveInterpreterTests.cs)

### 5.3 The move back on resume

- It is measured and skewed through the selected tool's axis map, so the `M204` limits apply to the axes that move. [GeneratedMoveTransformTests.TheMoveBackOnResumeIsMeasuredByTheToolsMap](../../SystemTests/Scenarios/Behaviour/Moves/GeneratedMoveTransformTests.cs), [GeneratedMoveTransformTests.TheMoveBackOnResumeIsSkewedThroughTheToolsMap](../../SystemTests/Scenarios/Behaviour/Moves/GeneratedMoveTransformTests.cs)

### 5.4 Temperature waits in a macro

- `M116`, `M190` and `M191` keep a movement lock held by the code that ran the macro, as `M109` does. [MovementLockTests.ATemperatureWaitInAToolChangeKeepsTheToolChangesLock](../../SystemTests/Scenarios/Behaviour/Moves/MovementLockTests.cs)

### 5.5 M108

- It ends a temperature wait from any input, including the one that is waiting. [M108Tests.EndsWait](../../SystemTests/Scenarios/Codes/Heat/M108Tests.cs), [M108Tests.EndsWaitsOnEveryChannel](../../SystemTests/Scenarios/Codes/Heat/M108Tests.cs)

## 6. G-code and expressions

### 6.1 Error handling

- `M140` and `M141` change nothing when `H` is refused. RepRapFirmware goes on to apply `S` and `R`. [M140M141Tests.ARefusedHChangesNothing](../../SystemTests/Scenarios/Codes/Heat/M140M141Tests.cs), [M140M141Tests.RefusesBadAssignment](../../SystemTests/Scenarios/Codes/Heat/M140M141Tests.cs)
- A refused `M207` changes nothing. RepRapFirmware keeps the values read before the refused one, and stops at the first tool. [M207Tests.ARefusedM207ChangesNothing](../../SystemTests/Scenarios/Codes/Tools/M207Tests.cs)
- `M207` checks its parameters when there are no tools. RepRapFirmware reads them only per tool. [M207Tests.M207WithNoToolsChecksItsParameters](../../SystemTests/Scenarios/Codes/Tools/M207Tests.cs)
- `M140`, `M141`, `M190` and `M191` report every heater of the slot, where RepRapFirmware reports the last. [M140M141Tests.ReportsEveryHeaterOfSlot](../../SystemTests/Scenarios/Codes/Heat/M140M141Tests.cs), [M190M191Tests.ReportsEveryHeaterOfSlot](../../SystemTests/Scenarios/Codes/Heat/M190M191Tests.cs)
- `M557` refuses fewer than 2 points along an axis and a third axis range. [M557Tests.M557RefusedByTheGridCheckLeavesItIntact](../../SystemTests/Scenarios/Codes/Compensation/M557Tests.cs), [M557Tests.M557RefusesThreeAxes](../../SystemTests/Scenarios/Codes/Compensation/M557Tests.cs)
- A refused `M557` leaves the grid as it was. RepRapFirmware keeps a grid its check rejected. [M557Tests.M557RefusedByTheGridCheckLeavesItIntact](../../SystemTests/Scenarios/Codes/Compensation/M557Tests.cs)
- `M915` tells every board when one refuses, as `M906` does. RepRapFirmware stops at the first. [M915Tests.M915ReportsABoardsRefusalAndStillTellsTheOthers](../../SystemTests/Scenarios/Codes/Drivers/M915Tests.cs)
- `M121` with no `M120` of its own file is an error and pops nothing. [M120M121Tests.M121WithoutM120IsAnError](../../SystemTests/Scenarios/Codes/Files/M120M121Tests.cs), [M120M121Tests.M121InAMacroCannotPopTheCallersLevel](../../SystemTests/Scenarios/Codes/Files/M120M121Tests.cs)
- A stack overflow is the error reply of the code that caused it. RepRapFirmware reports a message and replies OK. [M120M121Tests.M120BeyondTheStackLimitIsAnError](../../SystemTests/Scenarios/Codes/Files/M120M121Tests.cs), [M98Tests.NestingBeyondTheStackLimitAbortsEveryMacro](../../SystemTests/Scenarios/Codes/Files/M98Tests.cs)
- `M558` and `G30` carry on when a probe's board answers with a warning, and pass it on. [M558Tests.M558PassesOnABoardWarningAndKeepsTheProbe](../../SystemTests/Scenarios/Codes/Probes/M558Tests.cs), [G30Tests.G30WithTheBoardWarningWhenToldToWatchTheProbeStillProbes](../../SystemTests/Scenarios/Codes/Probes/G30Tests.cs)
- `G30 S-2` and `G30 S-3` change nothing when the probe does not trigger. [G30Tests.G30S2WithTheProbeNeverTriggeringLeavesTheToolOffset](../../SystemTests/Scenarios/Codes/Probes/G30Tests.cs), [G30Tests.G30S3WithTheProbeNeverTriggeringLeavesTheTriggerHeight](../../SystemTests/Scenarios/Codes/Probes/G30Tests.cs)
- `M569.4` sends each driver its own number, where RepRapFirmware sends the first driver's to every board. [M569Point4Tests.M569Point4PutsEachDriverOfAListIntoTorqueMode](../../SystemTests/Scenarios/Codes/Drivers/M569Point4Tests.cs)
- `M584` reports a step mode reset that a board does not answer as an error. [M584Tests.M584ReportsAStepModeResetThatWentUnanswered](../../SystemTests/Scenarios/Codes/Drivers/M584Tests.cs)
- `M92`, `M350` and `M584` refused part way send the boards what they applied before the refusal. RepRapFirmware keeps it in its own settings and tells no board. [M92Tests.M92KeepsAndSendsWhatItReadWhenAValueIsRefused](../../SystemTests/Scenarios/Codes/Drivers/M92Tests.cs), [M350Tests.M350KeepsAndSendsWhatItReadWhenAValueIsRefused](../../SystemTests/Scenarios/Codes/Drivers/M350Tests.cs), [M584Tests.M584WithARefusedPStillSendsTheMappingToTheBoards](../../SystemTests/Scenarios/Codes/Drivers/M584Tests.cs)
- An output that its board refuses is not recorded, as a refused heater or fan is not. [M950PortTests.APortThatIsInUseIsRefusedAndNotRecorded](../../SystemTests/Scenarios/Codes/Ports/M950PortTests.cs)
- A fan is created when its board answers with a warning, as a heater is. [M950FanTests.ABoardWarningStillCreatesTheFan](../../SystemTests/Scenarios/Codes/Fans/M950FanTests.cs)
- A general-purpose input is created when its board answers `M950 J` with a warning, as a heater is. [M950InputTests.ABoardWarningStillCreatesTheInput](../../SystemTests/Scenarios/Codes/Ports/M950InputTests.cs)
- A board that will not release the old pin of a general-purpose input adds a warning to the reply, as one that will not release an output's pin does. RepRapFirmware reports an error from that board as a separate error message. [M950InputTests.ABoardRefusingToReleaseTheOldPinIsAWarning](../../SystemTests/Scenarios/Codes/Ports/M950InputTests.cs)
- A refused `M570` changes nothing. RepRapFirmware keeps the new values when the heater's board refuses them or does not answer. [M570Tests.ARefusedFaultDetectionChangeIsNotRecorded](../../SystemTests/Scenarios/Codes/Heat/M570Tests.cs), [M570Tests.AFaultDetectionChangeTheBoardNeverAnswersIsNotRecorded](../../SystemTests/Scenarios/Codes/Heat/M570Tests.cs)
- A refused `M143` changes nothing. RepRapFirmware keeps the new monitor when the heater's board refuses it or does not answer. [M143Tests.ARefusedMonitorIsNotRecorded](../../SystemTests/Scenarios/Codes/Heat/M143Tests.cs), [M143Tests.AMonitorTheBoardDoesNotAnswerForIsNotRecorded](../../SystemTests/Scenarios/Codes/Heat/M143Tests.cs)
- `M950 H Q` is limited to 1000 Hz on an existing heater too. [M950HeaterTests.M950QLimitsTheFrequencyOfAnExistingHeater](../../SystemTests/Scenarios/Codes/Heat/M950HeaterTests.cs)
- `M950 H` with `C` and a bad `Q` is refused with the old heater still in place. RepRapFirmware has already deleted the old heater and released its pin. [M950HeaterTests.ABadFrequencyWithAPortKeepsTheOldHeater](../../SystemTests/Scenarios/Codes/Heat/M950HeaterTests.cs)
- A refused `M950 R` changes nothing. RepRapFirmware has already moved the spindle to the ports `C` names when it refuses a bad `T`, or a `K` or `L` with too many values. [M950SpindleTests.ABadSpindleTypeChangesNothing](../../SystemTests/Scenarios/Codes/Spindles/M950SpindleTests.cs), [M950SpindleTests.TooManyValuesWithAPortChangeNothing](../../SystemTests/Scenarios/Codes/Spindles/M950SpindleTests.cs)
- An `M308` that changes an existing sensor and has a parameter refused, such as `U` or `V` out of range, changes nothing, including the name `A` gives. RepRapFirmware has already renamed the sensor. [M308Tests.M308AmendmentRefusedForABadParameterKeepsTheName](../../SystemTests/Scenarios/Codes/Heat/M308Tests.cs)
- `M574` is refused as a whole when any axis is refused, and `P""` is refused with the axis' endstop left as it was. RepRapFirmware may already have moved or deleted an earlier axis' endstop, and deletes the endstop before refusing `P""`. [M574Tests.SeveralAxesWithoutAPinAreRefusedAsAWhole](../../SystemTests/Scenarios/Codes/Probes/M574Tests.cs), [M574Tests.EmptyPortLeavesAnExistingSwitchAlone](../../SystemTests/Scenarios/Codes/Probes/M574Tests.cs)
- A new sensor is `notReady` until it has been read, and times out after 2 s. RepRapFirmware's times out at once. [SensorManagerTests.ANewSensorIsNotReadyAndHoldsItsNumber](../../UnitTests/Heaters/SensorManagerTests.cs), [SensorManagerTests.ANeverReadSensorTimesOutAfterTwoSeconds](../../UnitTests/Heaters/SensorManagerTests.cs)
- A request from an expansion board for a firmware block past the end of the file gets one answer, `ErrBadOffset`. [M997ExpansionBoardTests.AnOffsetPastTheEndIsAFailedUpdate](../../SystemTests/Scenarios/Codes/Firmware/M997ExpansionBoardTests.cs)
- `M567` with fewer ratios than the tool has drives is an error, as too many are. RepRapFirmware replies with a message at success severity. [M567Tests.M567WithTooFewRatiosChangesNothing](../../SystemTests/Scenarios/Codes/Tools/M567Tests.cs)
- `M567` refuses a negative mix ratio. RepRapFirmware takes it, which runs that drive backwards and can make an extruder-only move's feed rate zero or negative. [M567Tests.M567WithANegativeRatioIsRefused](../../SystemTests/Scenarios/Codes/Tools/M567Tests.cs)

### 6.2 Replies

- The wording of reports and errors is not always RepRapFirmware's. Some is standardised, and some says more, such as the range a parameter takes.
- `M115` and `M115 B0` report DSF and DuetCANMaster. `M122` and `M122 B0` include a `Duet Control Server` section.

### 6.3 Meta G-code

- A variable cannot hold an object model reference, such as `var a = move.axes`.
- A collection of objects, such as `move.axes`, has no value. A collection of scalars has.
- An expression that cannot be evaluated is an error, not null.

## 7. Input shaping

- The expansion boards shape the moves, so the reported position leads the real one while accelerating.

## 8. A pause stops the machine sooner than RepRapFirmware's does

- `M25`, and a pause caused by an event, decelerates to a stop at the earliest segment boundary it can and drops the rest of the queue. RepRapFirmware stops only where the queue already slows down enough, so it usually runs out everything queued.
- Segments already sent to the boards are not recalled.
- A job paused inside a `while` loop carries on in the iteration it stopped in, with the local variables of that point. RepRapFirmware keeps the iteration count and the variables that it had read ahead to.
- A pause from inside the job file (`M25`, `M226`, `M600` and `M601`) runs out the queue, as in RepRapFirmware.
- An event that pauses the job in a macro that cannot be restarted runs out the queue and holds the macro at its next code, where the resume carries on. RepRapFirmware drops moves of the macro that it does not make after the resume.
- `M600` takes the place of a pause that waits for a macro to end. RepRapFirmware keeps the first request and forgets the `M600`.
- One pause serves every request made before it begins, except that a deferred `M600` still pauses the job when the macro ends. RepRapFirmware pauses again for a deferred request if the job was paused in the macro meanwhile.

[Pausing and resuming a job](pause-and-resume.md) describes the mechanics.

## Further reading

- [Endstops](endstops.md): the endstop path, in the order it runs
