# Wiki Inaccuracies

The following are places where the wiki disagrees with the RRF source code, or where the wiki is unclear. If you find any more, confirm RRF's behaviour on the emulation bench (`scripts/emulate.py run`, see [src/DuetEmulation/README.md](../../src/DuetEmulation/README.md)) and add them here.

## GCodes

Each GCode that has an inaccuracy should have its own subheading that matches the wiki (ie `### G1: ControlledLinear Move`). Link the wiki and permalink to the RRF source code, and give the emulation scenario that shows RRF's behaviour: its YAML inline, or its path if it is checked in.

### G53: Use machine coordinates

[Wiki](https://docs.duet3d.com/User_manual/Reference/Gcodes#g53-use-machine-coordinates) says the coordinates are "interpreted as machine coordinates, ignoring any coordinate offset of the workplace coordinate system currently in use, and also ignoring any tool offsets". RRF adds the tool's offset for the letter the code names ([DoStraightMove](https://github.com/Duet3D/RepRapFirmware/blob/25ec27aec3420b730b2f558aa0564a40247503d2/src/GCodes/GCodes.cpp#L2433-L2436)), and [ToolOffsetTransform](https://github.com/Duet3D/RepRapFirmware/blob/25ec27aec3420b730b2f558aa0564a40247503d2/src/GCodes/GCodes.cpp#L5015-L5025) subtracts the offset of each axis the letter's map drives, so with a tool that maps X onto U the U offset is not ignored: with offsets X5 U7, `G53 G1 X20` sends U to 18. It also keeps the babystep and the Z hop of a retracted tool, which the wiki does not mention. The scenarios are in [DECISIONS.md](DECISIONS.md) 32 and 33. DSF ignores the tool's map, its offsets, babystepping and the Z hop under `G53` (decisions 32 and 33). Reported as [RepRapFirmware#1388](https://github.com/Duet3D/RepRapFirmware/issues/1388) (the mapped tool) and [RepRapFirmware#1389](https://github.com/Duet3D/RepRapFirmware/issues/1389) (babystepping and the Z hop).

### G92: Set User Position

[Wiki](https://docs.duet3d.com/User_manual/Reference/Gcodes#g92-set-user-position) says "the machine position is updated as necessary taking into account tool offsets and workplace coordinate offsets", so with a workplace origin of X20, `G92 X50` would make the user position 50 and the machine position 70. RRF does not take the workplace offset into account: [SetPositions](https://github.com/Duet3D/RepRapFirmware/blob/25ec27aec3420b730b2f558aa0564a40247503d2/src/GCodes/GCodes3.cpp#L91-L99) assigns the value to `currentUserPosition` as it is, so the machine position becomes 50 and the reported user position 30. Tool offsets are taken into account, as the wiki says. RRF is more likely to be wrong here than the wiki: reported as [RepRapFirmware#1353](https://github.com/Duet3D/RepRapFirmware/issues/1353).

```yaml
name: g92 workplace origin
stacks: [rrf]
boards:
  1: EXP3HC
config: |
  M584 X1.0
  M92 X80
  M564 H0 S0
steps:
  - code: G10 L2 P1 X20
  - code: G92 X50
  - code: echo move.axes[0].machinePosition  # 50.000
  - code: echo move.axes[0].userPosition     # 30.000
```

### M4: Spindle On, Counterclockwise

[Wiki](https://docs.duet3d.com/User_manual/Reference/Gcodes#m4-spindle-on-counterclockwise) gives P as "Spindle slot (CNC mode only)", while its own notes say that in FFF mode M4 controls a spindle as in CNC mode. RRF reads P in every mode but laser mode: [case 3/4](https://github.com/Duet3D/RepRapFirmware/blob/25ec27aec3420b730b2f558aa0564a40247503d2/src/GCodes/GCodes2.cpp#L834-L848) branches only on laser mode, so `M4 P0` in FFF mode turns spindle 0 counterclockwise.

```yaml
name: wiki m4 p fff
stacks: [rrf]
boards:
  1: EXP3HC
config: |
  M950 R0 C"out4"
steps:
  - code: echo state.machineMode                         # FFF
  - code: M4 P0 S1000
  - code: echo spindles[0].state, spindles[0].current    # reverse 1000
```

### M5: Spindle Off

[Wiki](https://docs.duet3d.com/User_manual/Reference/Gcodes#m5-spindle-off) lists no parameters, and says M5 stops the current tool's spindle or every spindle. RRF also reads P, as M3 and M4 do: [case 5](https://github.com/Duet3D/RepRapFirmware/blob/25ec27aec3420b730b2f558aa0564a40247503d2/src/GCodes/GCodes2.cpp#L884-L900) stops only spindle P when it is given, whatever the current tool.

```yaml
name: wiki m5 p
stacks: [rrf]
boards:
  1: EXP3HC
config: |
  M950 R0 C"out4"
  M950 R1 C"out5"
steps:
  - code: M3 P0 S1000
  - code: M3 P1 S1000
  - code: M5 P1
  - code: echo spindles[0].state, spindles[1].state      # forward stopped
```

### M143: Maximum heater temperature

[Wiki](https://docs.duet3d.com/User_manual/Reference/Gcodes#m143-maximum-heater-temperature) differs from RRF in three places:

- It says "By default, monitor 0 is set up to generate a heater fault if a temperature limit is exceeded". RRF sets that monitor only when the heater is given a function, by `M140`, `M141` or a tool ([Heater::SetFunction](https://github.com/Duet3D/RepRapFirmware/blob/25ec27aec3420b730b2f558aa0564a40247503d2/src/Heating/Heater.cpp#L663-L687)); a heater with none reports all three monitors disabled.
- Its order dependency says `M143` must come after the `M140` or `M141` that makes the heater a bed or chamber heater. RRF keeps the monitors of an `M143` that came first: `SetFunction` sets the default monitor only if `monitorsSetByUser` is false, which a successful `M143` sets ([Heater::ConfigureMonitor](https://github.com/Duet3D/RepRapFirmware/blob/25ec27aec3420b730b2f558aa0564a40247503d2/src/Heating/Heater.cpp#L547)).
- It does not give S's range. RRF refuses a limit at or below -10C or at or above 2000C with "Invalid temperature limit" ([Heater::ConfigureMonitor](https://github.com/Duet3D/RepRapFirmware/blob/25ec27aec3420b730b2f558aa0564a40247503d2/src/Heating/Heater.cpp#L533-L539)).

```yaml
name: wiki m143
stacks: [rrf]
boards:
  1: EXP3HC
beforeConfig:
  - thermistor: { board: 1, port: temp0, celsius: 25 }
  - thermistor: { board: 1, port: temp1, celsius: 25 }
config: |
  M308 S0 P"1.temp0" Y"thermistor"
  M308 S1 P"1.temp1" Y"thermistor"
  M950 H0 C"1.out0" T0
  M950 H1 C"1.out1" T1
steps:
  - code: M143 H0                                        # Heater 0 monitor 0 is disabled (and monitors 1 and 2)
  - code: M143 H1 S100                                   # (empty)
  - code: M141 H1                                        # (empty)
  - code: echo heat.heaters[1].monitors[0].limit         # 100.0
  - code: M143 H0 S-10                                   # error: M143: Invalid temperature limit
  - code: M143 H0 S2000                                  # error: M143: Invalid temperature limit
```

### M570: Configure heater fault detection

[Wiki](https://docs.duet3d.com/User_manual/Reference/Gcodes#m570-configure-heater-fault-detection) does not give R's limit. RRF refuses an R above 50: [Heater::ConfigureFaultDetectionParameters](https://github.com/Duet3D/RepRapFirmware/blob/25ec27aec3420b730b2f558aa0564a40247503d2/src/Heating/Heater.cpp#L498) reads it with `TryGetLimitedUIValue('R', ..., 51)`.

```yaml
name: wiki m570 r
stacks: [rrf]
boards:
  1: EXP3HC
beforeConfig:
  - thermistor: { board: 1, port: temp0, celsius: 25 }
config: |
  M308 S0 P"1.temp0" Y"thermistor"
  M950 H0 C"1.out0" T0
steps:
  - code: M570 H0 R50                                    # (empty)
  - code: M570 H0 R51                                    # error: M570: parameter 'R' too high
  - code: M570 H0                                        # ... max 50 consecutive bad readings
```

### M574: Set endstop configuration

[Wiki](https://docs.duet3d.com/User_manual/Reference/Gcodes#m574-set-endstop-configuration) disagrees with RRF, or says nothing, in three places.

- K is "only for S2". RRF reads K whatever the type once an axis is given, and [range checks it](https://github.com/Duet3D/RepRapFirmware/blob/25ec27aec3420b730b2f558aa0564a40247503d2/src/Endstops/EndstopsManager.cpp#L489) against the number of Z probes, so `M574 X1 S3 K9` and `M574 X1 S1 P"..." K9` are refused.
- "`M574 X0` will delete the X endstop and free up any inputs that it was using". With P as well, RRF [configures a switch](https://github.com/Duet3D/RepRapFirmware/blob/25ec27aec3420b730b2f558aa0564a40247503d2/src/Endstops/EndstopsManager.cpp#L491-L514) without looking at the position: `M574 X0 P"1.io0.in"` claims the pin, and the endstop is reported as a low end switch. RRF is more likely to be wrong here than the wiki.
- What `P"nil"` does is not documented. RRF's [SwitchEndstop::Configure](https://github.com/Duet3D/RepRapFirmware/blob/25ec27aec3420b730b2f558aa0564a40247503d2/src/Endstops/SwitchEndstop.cpp#L66) hands it to [IoPort::AssignPort](https://github.com/Duet3D/RepRapFirmware/blob/25ec27aec3420b730b2f558aa0564a40247503d2/src/Hardware/IoPorts.cpp#L258), which takes `nil` as no pin, so `M574 X1 S1 P"nil"` creates a switch endstop that never triggers. `P"1.nil"` is sent to the expansion board, which refuses it ("Failed to activate input monitor on pin 255").

```yaml
name: wiki m574 k
stacks: [rrf]
boards:
  1: EXP3HC
config: |
  M584 X1.0
steps:
  - code: M574 X1 S3 K9                                  # error: M574: parameter 'K' too high
  - code: M574 X1 S1 P"1.io0.in" K9                      # error: M574: parameter 'K' too high
  - code: echo sensors.endstops[0] == null               # true
```

```yaml
name: wiki m574 x0 p
stacks: [rrf]
boards:
  1: EXP3HC
config: |
  M584 X1.0
steps:
  - code: M574 X0 P"1.io0.in"                            # (empty), CreateInputMonitorV1 for io0.in to board 1
  - code: echo sensors.endstops[0] == null               # false
  - code: M574                                           # X: low end switch connected to pin 1.io0.in, min interval 30ms
```

```yaml
name: wiki m574 nil
stacks: [rrf]
boards:
  1: EXP3HC
config: |
  M584 X1.0 Y1.1
steps:
  - code: M574 X1 S1 P"nil"                              # (empty), nothing on the bus
  - code: echo sensors.endstops[0] == null               # false
  - code: M574 Y1 S1 P"1.nil"                            # error: M574: Failed to activate input monitor on pin 255
  - code: echo sensors.endstops[1] == null               # true
  - code: M574                                           # X: low end switch connected to pin nil
```
