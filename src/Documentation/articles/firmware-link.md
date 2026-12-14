# Firmware link

The link is what connects DuetControlServer to the hardware. It has two halves that are easy to
confuse, because "the link" is used for both:

- **DCS to the native side.** [DuetRealtimeCore](components.md#duetrealtimecore) is a shared library
  loaded into the DCS process. DCS calls exported functions to submit moves and queue messages, and
  reads a ring buffer of events coming back. No serialisation, no sockets - a P/Invoke and a memcpy.
- **The native side to the controller.** DuetRealtimeCore's own thread runs an SPI transfer loop
  against DuetCANMaster on the Duet 3 mainboard. That is the wire, and it is SPI only: the USB
  transport is gone.

This replaced an arrangement where DCS itself drove the SPI link and RepRapFirmware sat on the other
end of it. Both the transport code and the traffic changed. What crosses the link now is moves, CAN
messages and their outcomes; what used to cross it - G-codes for another interpreter to run, macro
requests coming back, file I/O on the firmware's behalf, object model polls - has no counterpart,
because there is no second interpreter.

- Managed side of the boundary: `src/DuetControlServer/Link/Native/NativeLink.cs`,
  `Link/Native/LinkEvents.cs`
- Event dispatch and request handlers: `src/DuetControlServer/Link/LinkService.cs`
- Higher-level API (CAN requests, messages, emergency stop):
  `src/DuetControlServer/Link/LinkInterface.cs`
- Native transfer engine: `src/DuetRealtimeCore/src/SBC/SbcInterface.cpp`, `SBC/SbcTransfer.cpp`
- Wire format, shared by both builds: `lib/DuetSpiInterface/include/DuetSpiProtocol/MessageFormats.h`

## Layering

```mermaid
flowchart TD
    HANDLERS["Code handlers, MovePlanner<br/>(gcode-flow.md)"] --> LI["LinkInterface<br/>CAN requests, messages, e-stop"]
    LI --> NL["NativeLink<br/>P/Invoke into libduet_realtime_core.so"]
    MP["MovePlanner"] --> NL
    NL --> RING["outbound ring<br/>sequence-numbered commands"]
    RING --> XFER["SbcTransfer<br/>SPI master, TfrRdy-gated"]
    XFER <-->|"SPI"| CM["DuetCANMaster"]
    CM <-->|"CAN"| EXP["Duet3Expansion"]
    XFER --> EVENTS["inbound event ring"]
    EVENTS --> LS["LinkService<br/>dispatch on the managed side"]
```

Two rules shape this picture and are worth stating outright:

- **Every CAN message originates in DCS.** The native side builds no messages of its own; it stages
  what it is handed. That invariant held with one exception - the endstop wind-back - until that was
  moved up to DCS as well, taking the CANlib dependency out of DuetRealtimeCore with it.
- **The transfer loop must never block on managed work.** Everything inbound is posted to a ring and
  dispatched on a managed thread, so a slow object-model write cannot stall an SPI transfer.

## What goes down

`SbcRequest` (`MessageFormats.h`) is the whole outbound vocabulary:

| Request | Sent by | Meaning |
| --- | --- | --- |
| `ScheduleMove` | `MovePlanner` via the motion engine | One planned move, per-drive: steps, extrusion, and what stops each driver |
| `SendCANMessage` | `LinkInterface.SendCanMessageAsync` | A CAN message body for the controller to put on the bus ([CAN messages](can-messages.md)) |
| `ConfigCAN` / `EnableCAN` | Startup and `M952`/`M953` | Bus timing, and turning the bus on |
| `EmergencyStop` | `M112` | Stop everything, now |
| `Reset` | `M999` | Reset the controller |
| `WriteIap` / `StartIap` | `M997` | Stream the in-application programmer and launch it |
| `Message` | `M118` and diagnostics | Text for the controller to print on its own console |

Every command entering the outbound ring is given a **monotonic sequence number**. The path is FIFO
end to end, so one number describes every command up to it: after a successful transfer the native
side posts `OutboundDelivered(seq)`, and on a drop `OutboundDropped(seq)`. That is what lets a
fire-and-forget CAN message be resolved on delivery rather than on the memcpy that queued it, at a
cost of one event per transfer rather than one per message.

## What comes back

Inbound traffic is a ring of `InboundEventType` records, dispatched by `LinkService`:

| Event | What DCS does with it |
| --- | --- |
| `Message` | Route firmware text to the message log and any listening clients |
| `CanResponse` | Match the token to a pending CAN request and reassemble it, or route it as unsolicited traffic - board announcements, status reports, input changes, events |
| `MoveCompleted` / `MoveFailed` | Retire the move in `MotionTracker`, or report why it could not run |
| `MotionStopped` | An endstop cut a move short: the trigger time, the move id and the drivers that stopped ([Endstops](endstops.md)) |
| `CanMessagesSent` | What the controller made of the CAN messages it was asked to send |
| `OutboundDelivered` / `OutboundDropped` | Resolve or fail everything up to that sequence number |
| `ConnectionLost` / `ConnectionEstablished` / `ControllerReset` | Invalidate what the link was carrying, then raise the matching event |
| `RequestCompleted` | Complete an awaited request that carried a request id |
| `Log` / `MalformedPacket` / `FatalError` | Diagnostics from the native library, including the motion engine's `M111` debug lines ([Debug Logging](debug-logging.md)); the last one ends the link service |
| `CodeBufferUpdate` | Reported buffer space, kept for `M122` |

Note what is *not* in that list: no `ExecuteMacro`, no `DoCode`, no `AbortFile`, no file I/O. The
controller asks DCS for nothing except to be told what to do; macros are started by DCS itself
through `MacroRunner`, and the filesystem was always the SBC's.

## When the link drops

The transfer engine reports the outage where it observes it, rather than after the fact, and DCS
reacts in a fixed order:

1. `Invalidate()` - cancel pending CAN requests, discard queued moves, drop what was staged for a
   controller that may since have rebooted. Staged data is **not** replayed: a rebooted controller has
   no state to receive it, and one that merely stalled is about to be reconfigured anyway. `boards`
   and the global variables are cleared once per outage, so what `controller-disconnect.g` sets in a
   global is still there for `controller-reconnect.g`.
2. Raise `controller_disconnect`, which runs `sys/controller-disconnect.g` if the machine has one.
   Once per outage, whether the outage was seen as a timeout or as a reset.
3. On recovery, raise `controller_reconnect`. Its default action is to run `config.g`, because a
   controller that reset has lost every setting and something has to put them back. A machine that
   provides `sys/controller-reconnect.g` takes that responsibility on instead. Either way the link
   being up is what ends the `disconnected` status; the recovery decides what the machine does next,
   not whether it still counts as disconnected.

A controller that reboots quickly enough that no transfer ever failed is an outage all the same. The
restarted sequence numbers end the connection exactly as a timeout does, so the same two events
follow in the same order, with `param.P` = 1 on the disconnect to say that a reset is what noticed it.

Both events are DSF's own - RepRapFirmware has no equivalent because it *is* the controller. See
[Differences from RepRapFirmware](rrf-differences.md#4-events).

## Updating the main board

`M997` or `M997 B0` updates DuetCANMaster, which is module 0, so an `S` list has to include `0`. A list without it is refused. DuetCANMaster cannot write its own flash while it runs from it, so the in-application programmer (IAP) does that from RAM. Both files are looked for in the firmware directory and then in the system directory, and the code fails without touching the controller if either is not there:

| File | Named after |
| --- | --- |
| `DuetCANMaster_<board>.bin`, or the file `P` names | `boards[0].firmwareFileName` |
| `Duet3_SBCiap32_<board>.bin` | `boards[0].iapFileNameSBC` |

The update then runs in this order, and takes the link over completely once it has started:

1. `state.status` becomes `updating`, stays that way while the link is down, and everything waiting on the link is cancelled.
2. The first `WriteIap` packet stops the machine as an emergency stop does, which restarts the expansion boards and shuts down CAN. The controller then does nothing but load the rest of the IAP into the last 32 KB of its RAM.
3. `StartIap` starts the IAP. The controller no longer speaks the packet protocol from here on, and each transfer is one bare segment of 2 KB. The last segment is filled with `0xFF`. The IAP inverts the transfer ready pin each time it is ready for another transfer. This differs from DuetCANMaster, which holds the pin high while it is ready.
4. The IAP checks what it wrote against the length and CRC16 of the file. It erases the image after a bad checksum, so a retry sends all of it again, up to 3 times in all.
5. The IAP restarts the controller, DCS stops once the code has answered, and systemd starts it again to connect to the new firmware.

The flash is erased as the firmware is written, so the controller has no firmware if the update fails after step 3. After 3 bad checksums the code fails, the IAP leaves the board in its ROM bootloader, and `state.status` stops saying `updating`. The firmware then has to be installed over USB.

Updating the main board does not update its expansion boards. They restart with no configuration and announce themselves to the new firmware.

## Updating an expansion board

`M997 B<address>` updates the main firmware of an expansion board, and `M997 B<address> S3` its bootloader. Any other module number is refused. The firmware is taken from the firmware directory, and the code fails without touching the board if the file is not there:

| Module | File | Named after |
| --- | --- | --- |
| Main firmware | `Duet3Firmware_<type>.bin`, or `.uf2` if the board takes one | The board type the board reports |
| Bootloader | `Duet3Bootloader-<class>.bin` | The bootloader class the board reports |

The code only starts the update. The board restarts into its bootloader and fetches the file a block at a time with `firmwareBlockRequest` messages, which arrive unsolicited through the controller. DCS answers each with as many `firmwareBlockResponse` messages as the block takes, and the controller sends those without bit rate switching. `boards[].state` follows the update from there:

| State | Meaning |
| --- | --- |
| `flashing` | The board agreed to update. `state.status` is `updating` while any board is in this state |
| `resetting` | The end of the file has been served, and the board is writing it and restarting |
| `flashFailed` | The file could not be served, for example because the file is missing or the board asked for an offset past its end. The board restarts, and goes back to `running` if it still has firmware to announce itself with |
| `running` | The board announced itself, normally with its new firmware |

A flashing board leaves that state only through one of the others, so a board that stops responding after agreeing to update keeps `state.status` at `updating` until it next announces itself.

Updating a board does not restore its configuration. It restarts with none, as after `M999 B`, so the machine needs resetting once its boards are up to date.

## The wire format

A transfer carries one `SpiTransferHeader` followed by a sequence of packets, each an 8-byte
`PacketHeader` (request type, id, length, resend id) plus a 4-byte-aligned payload. The header carries
a format code, a protocol version, a sequence number (which is how a reset is detected), and CRC32s
over the header and the data.

Two fields ride in the header rather than in a packet of their own, and for the same reason: the **master clock** sample and the **hiccup time**. The SBC has no step clock, so it fits one to those samples and schedules every move by absolute start time in the result. What the fit rests on is the pairing between a tick count and the local time it was stamped with, and a packet is read after an unknown number of others - the header arrives at a fixed point in every transfer. The master clock is the controller's reading when the previous transfer completed, the one instant both sides observe: the SBC starts a transfer whenever it has a reason to, so a reading taken when the controller armed the transfer would precede it by anything up to the keep-alive interval. The SBC pairs the reading with its own timestamp of that previous transfer, and only while the link has been continuous since: the first transfer after a reconnect, and one whose sequence number shows the controller restarted, give no sample.

Each sub-exchange is gated by the `TfrRdy` line and either side can reject one, which is a protocol in
its own right: [SPI transfer state machine](spi-state-machine.md) documents both sides of it,
including how each recovers when the other desynchronises.

## See also

- [G-code flow](gcode-flow.md) - what happens before a move or a message reaches this layer
- [CAN messages](can-messages.md) - the message bodies this link tunnels
- [Endstops](endstops.md) - the one path where the link's latency is a design constraint
- [SPI transfer state machine](spi-state-machine.md) - one transfer, in full detail
