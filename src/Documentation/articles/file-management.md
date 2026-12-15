# File management

G-code addresses files with FatFs-style virtual paths (`0:/sys/config.g`), which is what a Duet's own
SD card looks like and what a decade of macros and slicer output expect. DSF has no real SD card - it
maps those paths onto a directory on the Linux filesystem, parses G-code metadata for the web
interface, and runs print jobs and macros out of that tree.

- Path mapping: `src/DuetControlServer/Files/FilePathResolver.cs`
- Jobs and macros: `src/DuetControlServer/Files/Job/`, `Files/CodeFile.cs`,
  `Files/MacroFile.cs`, `Files/MacroRunner.cs`
- File info: `src/DuetControlServer/Files/Parser/`
- Directory keys: `src/DuetAPI/ObjectModel/Directories/`

## Path mapping

`FilePathResolver` translates between virtual and physical paths
(`ToPhysical` / `ToVirtualAsync`):

- Drive `0:/` maps to the base directory, default `/opt/dsf/sd` (the `-b` / `--base-directory`
  option).
- Drives `1:/`, `2:/`, ... map to additional mounted [volumes](object-model.md#top-level-keys) via
  `Volumes[n].Path`.
- A leading-driveless relative path is resolved against a `FileDirectory` context (for example a macro
  name is resolved against the macros directory).

### Directory layout

The standard directories live under drive 0 and are exposed in the
[`Directories`](object-model.md#top-level-keys) model key:

| Key | Default | Holds |
| --- | --- | --- |
| `System` | `0:/sys/` | `config.g`, `config-override.g`, homing and other system macros |
| `GCodes` | `0:/gcodes/` | Print job files |
| `Macros` | `0:/macros/` | User macro files |
| `Filaments` | `0:/filaments/` | Per-filament configuration |
| `Firmware` | `0:/firmware/` | Firmware and IAP binaries |
| `Web` | `0:/www/` | DuetWebControl and plugin web assets |
| `Menu` | `0:/menu/` | 12864-display menu files (unused on the SBC) |

## Reading codes from files

A file on disk becomes codes through `CodeFile` (`Files/CodeFile.cs`), which parses lazily through a
`CodeParserBuffer` - one [`Code`](gcode-flow.md#the-code-object) at a time, tracking byte position and
line number. `CodeFile` is also where [flow control](gcode-flow.md#flow-control) (`if`/`while`/...)
lives: it keeps a stack of `CodeBlock`s and decides which lines to execute or skip based on evaluated
conditions and indentation.

### Print jobs

```mermaid
flowchart TD
    SEL["M23/M32 -> JobController.SelectFileAsync()"] --> OPEN["FileFactory.Create() -> CodeFile"]
    OPEN --> LOOP["JobReader read-ahead loop<br/>read a pool of codes"]
    LOOP --> READ["CodeFile.ReadCodeAsync()<br/>lazy parse + flow control"]
    READ --> PIPE["Code.ExecuteAsync()<br/>-> code pipeline"]
    PIPE --> LOOP

    LOOP -- "pause" --> PAUSE["JobReader.Freeze()<br/>the controller works out where to rewind to"]
    PAUSE --> REW["JobReader.RewindAsync(point)"]
    REW -- "resume" --> RUN["JobReader.RunAsync()"]
    RUN --> LOOP

    READ -- "M98, or a code that runs a macro" --> MAC["MacroRunner + ChannelProcessor.Push()"]
    MAC --> MACLOOP["MacroFile.RunAsync()<br/>buffered async execution"]
    MACLOOP -- "macro ends" --> POP["ChannelProcessor.Pop()<br/>restore parent codes"]
    POP --> LOOP
```

`JobController` (`Files/Job/JobController.cs`) owns the print lifecycle. `SelectFileAsync` opens the
file on the [`File` channel](gcode-flow.md#code-channels); a `JobReader` per stream then reads codes
and pushes them into the [pipeline](gcode-flow.md#the-five-stage-code-pipeline). File position
advances by `FilePosition + Length` per code and is published by the reader itself.

Selecting a file publishes its information in `job.file`, but `job.file.fileName` stays `null` until `M24` starts the file and goes back to `null` once the job has stopped, so a macro can test `job.file.fileName != null` to tell whether a file is being printed. `M36` with no file name answers for that file, and with `err` 1 while none is printing.

On **pause**, the reader is frozen, the controller works out where the machine will come to rest and
tells the reader to rewind there; on **resume** the reader is told to read on from that point. Which
position that is, and how a line the machine is half way through is finished rather than repeated, is
[Pausing and resuming a job](pause-and-resume.md). The rewind puts back the open blocks, including the iteration count of a `while`, and the local variables as they were at that point.

`M606 S1` **forks** the job (`ForkAsync`): a second stream on the [`File2` channel](gcode-flow.md#code-channels) reads on after the `M606`, with the open code blocks and local variables of that point, so two motion systems can print in parallel. `M26` seeks without either.

## Macros

A macro is a `MacroFile` (`Files/MacroFile.cs`), a `CodeFile` that runs its codes asynchronously on
the channel that owns it. `Files/MacroRunner.cs` is what starts one: it pushes a level onto that
channel's [pipeline stack](gcode-flow.md#channelprocessor-and-the-per-channel-stack), runs the macro,
waits for it, and pops the level again. Running on its own level is what makes a flush inside a macro
wait for the macro's codes rather than for whatever started it, and what lets macros nest without
interleaving. Nesting is capped at 10 levels, as RepRapFirmware caps its own stack.

Macros are started by DCS itself - nothing asks it to run one from outside any more:

| Macro | Started by |
| --- | --- |
| `config.g`, then `runonce.g` | The link coming up, on the `Trigger` channel |
| `config-override.g` | `M501` |
| Any file | `M98 P"..."` |
| `homeall.g`, `home<axis>.g` | `G28`, one macro at a time until every named axis is homed |
| `deployprobe<n>.g` / `retractprobe<n>.g`, `mesh.g`, `bed.g` | The probing codes |
| `tfree<n>.g`, `tpre<n>.g`, `tpost<n>.g`, or `tfree.g`, `tpre.g`, `tpost.g` where a tool has none of its own | A tool change |
| `<letter><number>.g` | A code no handler recognised - how a machine adds a code of its own |
| `heater-fault.g`, `driver-stall.g`, `controller-disconnect.g`, ... | An [event](rrf-differences.md#4-events), on the `Autopause` channel |

Codes from a macro are flagged `IsFromMacro`, plus `IsNestedMacro`, `IsFromConfig`, `IsFromConfigOverride` or
`IsFromSystemMacro` as applicable. `IsFromConfigOverride` covers `config-override.g` run by `M501` and every macro it calls. `IsFromSystemMacro` is load-bearing rather than informational: a
system macro's moves are not given the workplace offset, because `homeall.g` and friends work in
machine coordinates.

A macro can take parameters - `MacroRunner.TryRunAsync` seeds the macro's variable set, which is how an event macro reads `param.D`/`B`/`P`/`S`, how `M1234 X5` reaches `param.X` in `sys/M1234.g`, and how `M98 P"macro.g" A"text" S42` reaches `param.A` and `param.S` (M98 keeps `P`). Each value is read as an expression and keeps its type, so `E{"42"}` is a string and `Y{1,2,3}` an array, while `F1:2:3` is just `1`. A parameter with no value is an error.

`M98 R1` marks the level it runs on as restartable, and `M98 R0` clears the mark; with `P` present, `R` is a parameter for the macro instead. Every macro starts unmarked, and the mark of the level that called it comes back when it ends. The mark of the current level is published as `inputs[].macroRestartable`, and a pause interrupts a macro only if it and every macro below it on the stack are marked (see [Pausing and resuming a job](pause-and-resume.md)).

`M99` returns from the macro it is in: the codes before it finish, the codes after it are not run, and the code that started the macro carries on as though the macro had reached its end. Outside a macro, including in a job file, `M99` does nothing.

### The machine state stack

Every macro runs on a level of its channel's machine state stack, and so does every `M120` until its `M121`. A level saves the feed rate, relativity, units, plane, inverse time mode, volumetric extrusion and compatibility of the level below it, and they come back when the level is popped. A macro's level starts with inverse time mode and volumetric extrusion off, and an `M120` level with volumetric extrusion off. Each channel's `inputs[]` entry publishes the stack: `stackDepth` counts its levels, `inMacro` is true on any level inside a macro, `macroRestartable` is the current level's `M98 R` mark, and `currentFile` names the macro being run, or the job file on a file channel.

A level belongs to the file that pushed it. When a macro ends, whether it reaches its end, returns with `M99` or is aborted, the levels it left open are popped with its own and the state of the code that called it comes back. `M121` pops only an `M120` level of its own file, and fails with `Pop(): stack underflow on <channel>` when there is none, popping nothing. The levels a job file leaves open are popped when the job ends or is aborted, restoring the state from before them.

The stack holds 10 levels, macro and `M120` levels together. A code that would push an eleventh, whether `M120` or a code that starts a macro, fails with `Push(): stack overflow on <channel>`, and every file on the channel is aborted, the job with them on a file channel, so that a recursion or a loop pushing levels stops rather than failing on every pass.

The startup files `config.g`, `config-override.g` (`M501`) and `dsf-config.g`, and the macros they call, keep the interpreter state they finish with instead of restoring their caller's, apart from the compatibility. Every channel starts with absolute extrusion (`M82`), as in RepRapFirmware. When `config.g` finishes at startup, its state is copied to every other channel, so an `M83` in `config.g` makes jobs use relative extrusion too.

While a file is being simulated, `M98`, `M99`, `M120` and `M121` still run, so the simulation takes the same path through the file and its macros.

`M37` with no parameters reports whether a simulation is running. `M37 S` sets the simulation mode as RepRapFirmware numbers it (0 off, 1 debug, 2 normal, 3 partial) and saves the position and tool when a simulation starts.

For `config.g`, DCS injects synthetic codes (machine name, date/time) so the configuration reflects the host environment.

### config-override.g

`M500` writes `sys/config-override.g` and `M501` runs it, so that what a machine measured about itself survives a restart when `config.g` ends with `M501`. Each `M500` replaces the whole file, which holds, in order:

## File info parsing

`Files/Parser/FileInfoParser.cs` extracts metadata from G-code files for the web interface and the
`M36` command. It scans a bounded header and footer for slicer-specific comment patterns and reports:
print time and simulated time, layer height and layer count, per-extruder filament usage, object
height, the generating slicer, user-defined custom info, and embedded thumbnails.

Thumbnails are decoded under `Files/Parser/ImageProcessing/`: `ImageParser.cs` handles PNG/JPG/QOI
thumbnails embedded as base64 between `thumbnail begin`/`thumbnail end` markers, and
`IconImageParser.cs` decodes the proprietary RGB565 icon format to PNG. `M36.1` / `M36.2` stream
thumbnail data and file fragments on demand.

## See also

- [G-code flow](gcode-flow.md) - the pipeline these files feed, and the flow-control details
- [Pausing and resuming a job](pause-and-resume.md) - what a pause does to the loop above
- [Object model](object-model.md) - the `Job`, `Directories`, and `Volumes` keys
- [Differences from RepRapFirmware](rrf-differences.md)
