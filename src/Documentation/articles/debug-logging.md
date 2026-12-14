# Debug Logging

`M111` turns debug output on and off for one module at a time, as it does in RepRapFirmware. DuetControlServer writes the output to its log at the `Information` level, so it shows at the default log level: on a Pi, `journalctl -u duetcontrolserver -f` follows it. The flags are diagnostic state and are not in the object model; they are cleared when DuetControlServer restarts.

The native motion engine's debug output reaches the log through the same queue as its reports of moves finishing and stopping. When debug output arrives faster than DuetControlServer can write it, debug lines are dropped so that those reports still fit, and a warning says how many were dropped. Errors and warnings from the motion engine are logged at `Error` and `Warning` whatever `M111` has turned on.

## M111

| Parameter | Meaning |
| --- | --- |
| `P<n>` | The module, numbered as in RepRapFirmware (table below). A number that names no module is refused |
| `S1` / `S0` | Turn on the module's default flags, the lower eight (`0x00FF`), or turn them all off |
| `D<flags>` | Set the module's flags to this bitmap, up to `0xFFFF`. It takes precedence over `S` |
| `B<board>` | Send the code to an expansion board, which sets its own debug flags |
| `P-1` | DuetControlServer's log level instead of a module: `M111 P-1` reports it and `M111 P-1 S"<level>"` sets it (`trace`, `debug`, `info`, `warn`, `error`, `fatal` or `off`) |

With `P`, the module's flags are set to `D`, or from `S`, or cleared if neither is given. Flags without `P` are refused with `Use P parameter to specify which module to debug`, while `M111 S0` or `M111 D0` clears every module. Every form apart from `P-1` and `B` replies with the state of all modules:

```
Debugging on for modules: Move(4 - 0xff)
Debugging off for modules: Platform(0) Network(1) Webserver(2) Gcodes(3) Heat(5) ...
```

## Modules

The numbers are RepRapFirmware's, so `M111` lines from an RRF configuration select the same module. Every module can be turned on, but only those listed below write anything yet.

| Number | Module | Output |
| --- | --- | --- |
| 0 | Platform | |
| 1 | Network | |
| 2 | Webserver | |
| 3 | Gcodes | |
| 4 | Move | Move submission, endstops and probing (below) |
| 5 | Heat | |
| 6 | Kinematics | |
| 7 | InputShaping | |
| 8 | Debug | |
| 9 | PrintMonitor | |
| 10 | Storage | |
| 11 | PortControl | |
| 12 | DuetExpansion | |
| 13 | FilamentSensors | |
| 14 | WiFi | |
| 15 | Display | |
| 16 | SbcInterface | |
| 17 | CAN | Every CAN message DSF sends and receives, and every move it schedules (below) |
| 18 | Expansion | |

## Move (P4)

The Move flags are bits of the `D` bitmap, numbered as RepRapFirmware's `MoveDebugFlags`. Both DuetControlServer and the native motion engine read them.

| Bit | Flag | Output |
| --- | --- | --- |
| 1 | PrintAllMoves | Every move as it is submitted and as the motion engine prepares it; for moves that watch an endstop or probe, what was armed, the stop, where each stopped drive was put, and the axes' resulting position and homed state |
| 8 | Lookahead | Each lookahead error in the motion engine: a move whose speed or acceleration lookahead had to change by more than rounding error accounts for, with the move. Not in the default flags, so it needs `D` (for example `M111 P4 D258` for bits 1 and 8) |

The other flags (`PrintBadMoves` 0, `CollisionData` 2, `ZProbing` 9, `AxisAllocation` 10, `SimulateSteppingDrivers` 11, `Segments` 12, `PhaseStep` 13, `PrintTransforms` 14, `HaltOnBadMotion` 15) are accepted and write nothing yet.

`M111 P4 S1` followed by a homing move on X (`G1 H1 X-250 F3000`, endstop `1.io0.in`) that its endstop stops at once logs:

```
Arming X: InputPin endstop at the low end, not triggered; switch 0 on 1.io0.in active high, open
Move 1 submitted to ring 0: G1 H1 (Homing) from X0.000 Y0.000 Z0.000 to X-250.000 Y0.000 Z0.000 at 50.0 mm/s, watching X: endstop 0.0 on board 1 stops Group 0
pr 2 ts=341545 DDA: s=250 vec=[-1 0 0 ...]
a=8.8889e-10 reqv=6.6667e-05 startv=0.0000e+00 topv=6.6667e-05 endv=0.0000e+00 cks=3825000 id=1 fl=0x002462
Motion stopped for move 1, triggered at step clock 310023: drivers 1.0
Endstop stopped driver 1.0 of drive 0 0 steps into move 1, at 0 on the way to -20000; reverted, drive set to 0
Move 1 retired on ring 0; it checked endstops
Move 1 completed on ring 0 (1 completed there in all)
Concluded move #1, H1: X homed to 0.000; X at 0.000 homed
```

| Line | Written by |
| --- | --- |
| `Arming ...` | Each axis' endstop as the move arms it: its type and end, whether it already reads as triggered, and for a switch each port, its active level and whether it is closed. A Z probe used as an endstop shows the probe's type, port, reading and threshold; a stall endstop shows the drivers it watches. An axis whose endstop is already triggered is logged as held where it is |
| `Move <id> submitted ...` | The move as DuetControlServer hands it to the motion engine: its id, ring, `G0`/`G1` and `H` mode, start and end in machine coordinates, feed rate, and the input each drive watches |
| `pr ...` | The motion engine's prepared move, in RepRapFirmware's format |
| `Motion stopped ...` | The controller's report of an endstop stopping the move: the trigger time in step clocks and the drivers that stopped |
| `Endstop stopped driver ...` | Where the stopped drive was in microsteps and where the move was taking it, and the position it was set to |
| `Move <id> retired ...` | The motion engine as it finishes the move: the motor positions in microsteps the move ended at, as `Move <id> retired on ring <ring> at motor positions [...]`. A move that watches an endstop or probe only says that it did, because it may have stopped short of its end point; where it stopped is in the `Endstop stopped driver` line |
| `Move <id> completed ...` | DuetControlServer's handling of the motion engine's report of the move finishing, with the number of moves the ring has completed |
| `Concluded ...` | Each armed axis' position and homed state once the move is over |

A `G30` probing move adds `Arming probe ... for a dive to Z<target>` with the probe's reading before it starts and `Probing move ended with Z at <z>` after it stops.

## CAN (P17)

Any CAN flag turns on the same output, as in RepRapFirmware, so `M111 P17 S1` is enough. Each message is shown with its fields decoded from the CAN schema, as compact JSON: a generic message by parameter letter, any other by field name. A payload that cannot be decoded is shown in hex after `raw`.

Accelerometer and closed loop data are shown by their length only, such as `AccelerometerData: 64 bytes`: they arrive hundreds of times a second during a capture, and their samples are in the file the capture writes.

CAN traffic is logged only while a CAN flag is set, at any log level, and the flags start cleared. To see the requests `config.g` makes, put `M111 P17 S1` at the start of `config.g`. Traffic before that line runs is not logged.

`M111 P17 S1` followed by a homing move on X (`G1 H1 X-250 F3000`, endstop `1.io0.in`) and the creation of a fan on `1.out3` that the board answers with `fan created` logs:

```
ScheduleMove 1 at 358002: 75000+3675000+75000 clocks over 250.000mm (accel to 2.500, decel from 247.500), v 0.0000e+00/6.6667e-05/0.0000e+00 mm/clk, a 8.8889e-10/-8.8889e-10 mm/clk^2, flags 0x0c endstops last, 1 drivers
ScheduleMove 1 driver 1.0: steps -20000, stops on board 1 input 0x1000, group 0, action group
CAN tx 10 to 1: M950Fan, reply StandardReply, request id 0x7FF for the controller to replace: {"F":0,"Q":250,"C":"out3","K":2}
CAN tx 10: controller reports Ok
CAN rx 10 from 1: StandardReply fragment 0: {"Text":[102,97,110,32,99,114,101,97,116,101,100],"TextString":"fan created","RequestId":0,"ResultCode":"Ok","FragmentNumber":0,"NumWords":0,"MoreFollows":false,"Extra":0}
CAN rx 10 from 1: StandardReply complete, result Ok, extra 0, text "fan created"
```

| Line | Written by |
| --- | --- |
| `CAN tx <token> to <board>: ...` | A message DuetControlServer hands to the controller: the token that ties the lines about it together, the board it is addressed to, its type, `(response)` if it answers something a board sent, the reply it expects or `no reply`, and its payload. A message that expects a reply carries the placeholder request id `0x7FF`, which the controller replaces with one it allocates before the message reaches the bus, so the request id shown is not the one the board sees |
| `CAN tx <token>: controller reports <status>` | What the controller made of the message: `Ok` once it has passed it to the CAN peripheral, or why it could not send it or got no reply in time (`ResponseTimeout`, `BusError`, `NoBuffer`, ...) |
| `CAN rx <token> from <board>: <type> fragment <n>: ...` | One frame of the reply, decoded. `more follows` is added when the reply continues in another frame |
| `CAN rx <token> from <board>: <type> complete, ...` | The reply once all its fragments are in: its result, and for a standard reply the extra byte and the text of all its fragments together |
| `CAN rx from <board>: <type>: ...` | A message a board sent unasked, such as a status report, an announcement, an input change or an event, decoded |
| `ScheduleMove <id> at <time>: ...` | A move the motion engine hands the controller, which turns it into one movement message per board: its id, the step clock it starts at, its acceleration, steady and deceleration times in step clocks, its length and where acceleration ends and deceleration starts, its start, top and end speeds, its acceleration and deceleration, and its flags (`shaping` for input shaping, `pressure-advance`, `endstops` for a move the controller stops on an input, `last` for the last packet of a move split across several) |
| `ScheduleMove <id> driver <board>.<driver>: ...` | Each driver of the move: its steps, or an extruder's extrusion in microsteps, and for a driver an input stops, the board and handle of that input, the group of drivers it belongs to and what a trigger stops (`driver`, `group` or `all`) |

The controller also exchanges CAN messages that DuetControlServer never sees, so they are not logged: the time sync it broadcasts, the movement messages it builds from each `ScheduleMove`, the stops it sends when an endstop triggers, and the replies to those.
