# CAN message format generator

The Duet 3 CAN message formats used to exist twice: as packed C++ structs in CANlib's
`lib/CANlib/src/CanMessageFormats.h`, and as a hand-written C# mirror in
`src/DuetControlServer/Link/Protocol/CanMessages`. Keeping two independent transcriptions of ~60 bit-packed
wire formats in step is tedious and easy to get subtly wrong — a mistake that shows up as corrupted
messages on the bus rather than as a compile error.

This tool removes the duplication. Both representations are generated from one neutral description:

```
Schema/can-messages.json
        |
        +--> generated/cpp/CanMessageFormats.h                                  (drop-in for CANlib)
        +--> generated/cpp/CanMessageGenericTables.h                            (drop-in for CANlib)
        +--> generated/cpp/CanSettings.h                                        (drop-in for CANlib)
        +--> generated/cpp/HeaterModel.h, HeaterModel.cpp                       (drop-in for CANlib)
        +--> src/DuetControlServer/Link/Protocol/CanMessages/Generated/*.cs     (DuetControlServer)
        +--> generated/cpp/CanMessageLayoutProbe.cpp                            (C++ conformance harness)
        +--> generated/cpp/CanMessageGenericTablesProbe.cpp                     (C++ conformance harness)
        +--> generated/cpp/CanMessageBehaviourProbe.cpp                         (C++ conformance harness)
        +--> src/UnitTests/Link/CanMessageLayout.g.cs                           (C# conformance harness)
        +--> src/UnitTests/Link/CanGenericTableLayout.g.cs                      (C# conformance harness)
        +--> src/DuetControlServer/Link/Protocol/Shared/CanMessageType.g.cs     (DuetControlServer)
```

## Usage

```sh
scripts/codegen.py            # regenerate everything from the schema
scripts/codegen.py --check    # fail if the checked-in output is stale (for CI)
scripts/codegen.py --verify   # check the generated C++ layouts against CANlib's own header
```

The generated files are checked in, so neither the DSF build nor the CANlib build *runs* this tool.
Re-run `scripts/codegen.py` after editing the schema and commit the result.

DuetControlServer does carry a `ProjectReference` to it, with `ReferenceOutputAssembly="false"` and
`Private="false"`, so that the generator is compiled alongside the code it generates — a schema or emitter
change that no longer builds is caught by an ordinary DCS build rather than by the next `scripts/codegen.py`.
Nothing from the tool is referenced by or copied into DCS.

A DCS build also runs `--check` before compiling and fails if the checked-in output no longer matches the
schema, so an edit to `can-messages.json` cannot quietly leave the generated files behind. It only reports;
regenerating stays a deliberate `scripts/codegen.py`, because a build that rewrote tracked source files would
do it during every publish and deploy as well. The check is skipped when nothing it depends on has changed,
and `-p:SkipCanMessageCheck=true` turns it off.

`scripts/codegen.py --verify` needs a host C++ compiler and the `CANlib`, `RRFLibraries` and `CoreN2G`
submodules (`git submodule update --init lib/CANlib lib/RRFLibraries lib/CoreN2G`).

## How the layouts are guaranteed to match

The generator computes the byte and bit layout of every struct itself, reproducing what GCC does for a
`__attribute__((packed))` struct on a little-endian target:

* a bit cursor runs through the struct;
* a bitfield is placed at the cursor and advances it by its width, with **no** padding and **no** regard for
  the declared storage type — so bitfields straddle byte and storage-unit boundaries, and consecutive
  groups of different storage types pack together;
* a non-bitfield member first rounds the cursor up to the next byte boundary;
* the struct size is the cursor rounded up to a whole number of bytes.

Those rules were established empirically against g++, not assumed. Two of CANlib's messages depend on the
sharp edges: `CanMessageSetDefaultHeaterModel` and `CanMessageDeleteFilamentMonitor` declare 17- and 20-bit
groups that make the message an odd 5 bytes long, and `FilamentMonitorDataV2` has a 31-bit group, so its
second group starts at bit 31 rather than on a byte boundary. The generator reproduces all of this.

That computed layout is then asserted in both languages by generated harnesses:

* **`CanMessageLayoutProbe.cpp`** checks the size of every struct, the offset of every plain member, and —
  by setting each bitfield to all ones on an otherwise-zeroed struct and comparing the raw bytes — the exact
  bit position and width of every bitfield. It is compiled **twice**: once against CANlib's hand-written
  header, which proves the schema describes the real message formats faithfully, and once against the
  generated header, which proves the two are equivalent. `verify-cpp-layout.sh` also compiles CANlib's own
  `.cpp` files against the generated header to confirm it is a genuine drop-in replacement, not merely
  layout-compatible.
* **`compare-method-surface.py`** diffs the method surfaces of the two headers: same methods on the same
  structs, with the same arity and qualifiers. Layout checks are blind to methods, and only three of
  CANlib's translation units are available here, so a method that only RepRapFirmware or Duet3Expansion
  calls could otherwise disappear unnoticed — which is exactly what happened to
  `FilamentMonitorDataV2::ClearReservedFields` and to both structs' constructors. The generated header is
  allowed to add `const` and `constexpr` where CANlib omits them, since those only widen what callers may
  do; anything else must match.
* **`CanMessageLayout.g.cs`** asserts the same expectations against the generated C# structs as an NUnit
  fixture, so `scripts/test.py unit` catches any C#-side drift.

Both harnesses currently make 489 checks over 80 structs and 216 bitfields. The generic message parameter
tables are checked the same way, by `CanMessageGenericTablesProbe.cpp` and `CanGenericTableLayout.g.cs`:
143 checks over 22 tables and 121 parameters. Nothing takes a struct's size on trust.

A struct says which generated header it belongs to with `cppHeader`, because CANlib spreads these types over
more than one and a generated header only stays a drop-in if it holds exactly what the original did —
`CanSettings.h` carries `CanUserAreaData` and the flash offsets alongside `CanTiming` for that reason, and
`verify-cpp-layout.sh` compiles CANlib's `CanSettings.cpp` against it to prove the point.

A header can also name a `source`, for a type whose methods CANlib defines out of line. `HeaterModel.h` is one: its methods are declared in the generated header and defined in the generated `HeaterModel.cpp`, so the pair replaces CANlib's pair. Layout checks cannot see what a method computes or what a named value holds, so `CanMessageBehaviourProbe.cpp` prints every value of those structs and the result of every method on each value, and on an instance with every field set so that no branch hides behind a zero, for a fixed set of arguments. `verify-cpp-layout.sh` builds it three times — with CANlib's header and source, with the generated ones, and with the generated header linked to CANlib's source, which only links if the declarations match CANlib's definitions — and the three outputs have to be identical.

## Schema

`Schema/can-messages.schema.json` describes the whole file as JSON Schema, and `can-messages.json` points at
it with `$schema`, so an editor completes and checks the keys as you type. The generator ignores keys it does
not recognise, which makes a misspelt one do nothing at all rather than fail; the schema is what turns that
back into a visible error. It also pins down which numeric-looking values are written as strings — a
constant's `value`, an array's `length` — since the loader reads those as strings and rejects a number.

The generator validates the document against it on every run, before reading anything, and stops with the
offending locations if it does not conform, so `scripts/codegen.py` and `scripts/codegen.py --check` both enforce
it. Errors are reported as `/structs/11: Some additional properties did not match the required schema:
["requestIdFeild"]`, naming the path through the document. Where a value has to be one of several forms — a
statement, an enum entry — only the form it came closest to matching is reported, since the others describe
what the author did not mean.

### Structs

```jsonc
{
  "name": "CanMessageReset",
  "doc": "Reset message",                  // string or array of lines
  "messageType": "reset",                  // CanMessageType enumerator; C# gets the PascalCase spelling
  "requestIdField": "requestId",           // generates SetRequestId; otherwise ClearReservedFields is generated
  "members": [ ... ],
  "methods": [ ... ]
}
```

Other struct-level keys:

| Key | Meaning |
| --- | --- |
| `packed` | Defaults to `true`. `false` gives natural alignment (`HeaterModel`, `MinCurMax`, `ShapingPair`). |
| `emit` | Which languages get a definition. `["csharp"]` mirrors a type CANlib declares in another header. |
| `existing` | Where a non-emitted type lives in each language. |
| `isUnion` | All members sit at offset 0. |
| `nestedIn` | C++ nests the struct inside its parent; C# emits it at the top level. |
| `templateParam` / `instantiations` | C++ keeps the template; C# gets one concrete struct per instantiation. |
| `setRequestIdAlsoClears` / `clearAlsoClears` | Non-reserved fields those helpers also zero. |
| `clearReservedFields` | Forces `ClearReservedFields` on a struct that is not itself a message. |
| `cppStaticAsserts` | Extra `static_assert`s copied into the C++ header verbatim. |
| `values` | Named values of the struct, such as CANlib's default heater models: `constexpr` variables after it in C++, static properties of it in C#. Each gives every non-reserved field as an expression, so a field added later cannot be left out silently; reserved fields are zero. |

### Members

```jsonc
{ "kind": "field",    "name": "timeSent", "type": "u32" }
{ "kind": "array",    "name": "text",     "type": "char", "length": "60" }
{ "kind": "bitfield", "storage": "u16", "fields": [
    { "name": "requestId", "width": 12 },
    { "name": "zero",      "width": 4, "reserved": true } ] }
{ "kind": "union", "anonymous": true, "alternatives": [ ... ] }
```

Types are `u8`/`i8`/`u16`/`i16`/`u32`/`i32`/`u64`/`i64`/`f16`/`f32`/`char`/`bool`, or the name of another
struct. Bitfields may be marked `bool` (a `bool` property in C#) or `signed` (sign-extended on read).
`reserved` marks a spare field that the generated `SetRequestId`/`ClearReservedFields` zero. `unaligned`
makes the C++ side use the `LoadLE`/`StoreLE` helpers. `cppAccessPath` records that CANlib reaches the
member through a sub-struct, which only affects the C++ probe.

A field that carries one of the [enums](#enums-constants-and-addresses) names it with `enum`, which types the
C# side as that enum rather than as the integer it travels as. It works on a bitfield and on a scalar field:

```jsonc
{ "name": "resultCode", "width": 4, "enum": "GCodeResult" }                    // public CodeResult ResultCode { ... }
{ "kind": "field", "name": "errorCode", "type": "u8", "enum": "TemperatureError" }   // public TemperatureError ErrorCode { ... }
```

The name is CANlib's, as in the `enums` section; the C# side uses that enum's `csharpName`, so a caller
cannot pass an unrelated number where a result code or a sensor error is expected. Nine fields carry one:
the four `resultCode`s, `CanSensorReport.errorCode`, `CanHeaterReport.mode`, `heaterFunction`, a filament
monitor's `status` and an event's `eventType`. C++ is untouched: CANlib declares all of these as plain
integers and assigns casts to them, so the generated header would stop being a drop-in if it named the enum.

A scalar field is stored as the integer it travels as, in a private field, and the enum-typed property casts to and from it, as a bitfield's does. The storage cannot be the enum itself: an enum declared outside this tool, such as DuetAPI's `TemperatureError`, may be built on a wider integer, which would overlap the fields after it. The C# harness writes all ones through each such property and checks that only the field's own bytes change.

The generator checks that the enum exists and that the generated file can name it, that every enumerator
fits — in the field's width for a bitfield, in the same underlying integer for a scalar field — and rejects
an enum-typed field that is also `reserved` or cleared by `SetRequestId`, since those clears are generated
as an assignment of `0`.

### Methods

Method bodies are written once, in a small neutral language, and rendered into both targets:

```jsonc
{
  "name": "GetActualDataLength", "returnType": "usize",
  "body": [ { "return": "(sizeof(self) - sizeof(perDrive)) + (numDrivers * sizeof(elem(perDrive)))" } ]
}
```

Statements are `return`, `set`/`to`, `orWith`/`value`, `storeLE`/`to`, `incr`, `let`, `if`/`then`/`else` and
`forRange`/`body`. Expressions are ordinary C-like infix, plus these intrinsics:

| Intrinsic | C++ | C# |
| --- | --- | --- |
| `sizeof(x)` | `sizeof(...)` | resolved to an integer literal |
| `countof(a)` | `ARRAY_SIZE(a)` | resolved to an integer literal |
| `elem(a)` | `a[0]` | element of `a` |
| `strnlen(a[, max])` | `Strnlen(a, ...)` | `CanText.Strnlen(...)` |
| `popcount(x)` | `Bitmap<uint32_t>(x).CountSetBits()` | `BitOperations.PopCount(x)` |
| `loadLE(f)` / `storeLE` | `LoadLEF32(&f)` etc. | direct field access (`Pack = 1` handles it) |
| `u8(x)`, `u32(x)`, … | C-style cast | C# cast, with `bool` mapped to 0/1 |
| `self` | `*this` | the enclosing struct |
| `pow(x, y)` | `powf(x, y)` | `MathF.Pow(x, y)` |
| `fsquare(x)` | `fsquare(x)` (RRFLibraries' `SimpleMath.h`) | `CanMath.Square(x)` |

`SetRequestId` and `ClearReservedFields` are **not** written in the schema. They are derived from which
fields are marked `reserved`, so the two languages can never disagree about what gets zeroed.

### Constructors

Two of CANlib's payload structs are built through constructors rather than setters, and
`DriverStateControl`'s parameterless one is what zeroes its reserved bits. A `constructors` array
reproduces them:

```jsonc
"constructors": [
  { "init": [ { "name": "mode", "value": "0" } ] },                    // DriverStateControl() noexcept : mode(0) { }
  { "explicit": true,
    "params": [ { "name": "m", "type": "u16" },
                { "name": "idlePc", "type": "u16", "default": "0" } ],
    "init": [ { "name": "mode", "value": "m" } ] },
  { "params": [ ... ], "body": [ ... ] }                               // an ordinary body instead of an init list
]
```

Constructors are emitted for C++ only: a C# struct cannot reproduce a zero-initialising parameterless
constructor, because `default` and array allocation bypass it. Where C# needs the same functionality the
schema declares an ordinary `Set` method with `"emit": ["csharp"]`.

## Generated C# conventions

* `[StructLayout(LayoutKind.Explicit, Pack = 1, Size = N)]` with a generator-computed `[FieldOffset]` on
  every field, so the layout is stated outright rather than inferred from CLR sequential-layout rules.
  Explicit layout is also what makes the C++ unions expressible.
* Bitfields become properties over a private backing integer, one per declared group where the group is a
  workable size. The three groups that are not (see above) fall back to a byte buffer addressed by absolute
  bit offset through `CanBitFields`.
* Fixed C arrays become `[InlineArray]` buffer structs (`ByteArray56`, `PerDriveValuesArray8`, …) so they
  stay blittable for `MemoryMarshal`.
* `char` arrays additionally get a `…String` property that decodes up to the first null byte.
* Names are PascalCased. Where PascalCasing would collide a constant with a field that C++ distinguishes by
  case alone — `CanMessageEnterTestMode`'s `Passwd` constant and `passwd` field — the constant takes a
  `Value` suffix (`PasswdValue`).

### CanFrameDecoder

`CanFrameDecoder.g.cs` is the generated half of `CanFrameDecoder`, which turns any payload into a JSON object for logs and captures without reflection, so it works under Native AOT. It switches on the message type to a method per struct that writes the struct's public fields and properties under their C# names. A value whose bytes the payload does not wholly carry is left out: a field, nested struct, enum or bitfield past the end of the payload is missing, an array holds only the elements the payload carries, and a `…String` property only the characters it carries. A generic message is decoded by parameter letter through `CanGenericParser.GetParameters`, which leaves out the parameters the same way. Generation fails if two messages share a type, except two generic tables of which the shorter lays out its parameters as the longer one's first ones; the longer table then decodes both. That is M569.6, whose status query is the tuning command cut short, so the status query's `v` is shown as `V`.

## Message types

`CanMessageType` is the id a message travels under, so a value that disagrees with CANlib does not produce a
malformed message — it produces a well-formed one that the board hands to the wrong handler, which none of the
layout or table checks would notice. It is generated from the schema too:

```jsonc
"messageTypes": {
  "values": [
    { "section": "High-priority requests sent by the main board" },
    { "name": "emergencyStop", "value": 0 },
    { "name": "unused_was_movement", "value": 50, "retired": true },
    { "name": "noReply", "value": "unusedMessageType", "emit": ["csharp"] }
  ]
}
```

A `retired` id is emitted as a comment rather than dropped: the comment is the record that the number is
spent, and reusing one would have an expansion board on older firmware act on a message that now means
something else. `value` may name another enumerator to alias it, and `emit` narrows an entry to one language —
`noReply` is how DCS spells "expecting no reply" and has no counterpart in `CanId.h`.

`compare-message-types.py` checks the schema against `CanId.h` in both directions, ids and names, retired
entries included, so an id CANlib adds is reported as well as one the schema gets wrong.

## Generic messages

Around twenty of the messages do not have a struct of their own. They share `CanMessageGeneric`, whose
payload is a `paramMap` bitmap plus the values of whichever G-code parameters are being sent, and a
**parameter table** tells both ends what those parameters are:

```jsonc
{
  "name": "M950FanParams",
  "messageType": "m950Fan",                 // where exactly one message type uses this table
  "params": [
    { "letter": "F", "type": "uint16" },
    { "letter": "Q", "type": "pwmFreq" },
    { "letter": "C", "type": "reducedString" },
    { "letter": "K", "type": "float", "doc": "tacho pulses/rev added at 3.5" },
    { "letter": "L", "type": "uint16Array", "maxLength": 4 }
  ]
}
```

Types are the `ParamDescriptor::ParamType` enumerators under schema names: `uint8`…`uint64`, `int8`…`int32`,
`float`, `float16`, `pwmFreq`, `char`, `string`, `reducedString`, `localDriver`, and the array types
`uint8Array`, `uint16Array`, `uint32Array` and `floatArray`, which need a `maxLength`.

The sender packs the parameters it is sending in table order with no padding of any kind — a fixed-size
parameter takes its element size, a string its bytes plus a null terminator, an array a length byte followed
by its elements — and sets bit *i* of `paramMap` for entry *i*. **A new parameter must therefore be added at
the end of its table**, or the paramMap bits and offsets of every existing one shift.

A letter outside `A..Z` cannot be supplied by a G-code command. CANlib uses that both to retire an entry
while keeping its position (`M569.1`'s `h`) and to reserve a parameter that the sender fills in itself
(`M915`'s `d`, a driver bitmap), so the generated code still lets a caller set one.

Each table produces:

* an entry in the C++ `CanMessageGenericTables.h`, with CANlib's per-entry macros expanded;
* an entry in `CanGenericTables`, plus the `CanParamType` and `CanParamDescriptor` that describe it.
  `CanParamType` keeps CANlib's numbering because the low nibble is the element size, which decides how far
  each parameter advances the write cursor;
* a message type — `CanMessageM950Fan` and so on — which is a `CanMessageGeneric` that knows the
  `CanMessageType` its table is sent under and the parameters it can carry, so it is built and sent like any
  other message. It wraps the body in a single field at offset 0 rather than restating its fields, so the wire
  format is inherited and cannot drift, and it computes its own `GetActualDataLength()` by walking the table
  — without that, the interface default would report `sizeof` and pad every message out to the full data area.

Every parameter is a nullable property, because a generic message says which parameters it carries rather
than giving every one of them a value: a property reads back null when the message is not carrying it, and
assigning null takes it back out. The letters and their types are therefore checked by the compiler, and the
parameter table and message type never appear at the call site:

```csharp
CanMessageM950Fan message = new();
message.FromCode(code);          // whatever the command supplied, converted per the table
message.F = fanNumber;           // and whatever the main board fills in itself
// message.K = "oops" does not compile, and there is no Z

await linkInterface.SendCanMessageAsync(address, message, CanMessageType.StandardReply);
```

`FromCode` is the equivalent of RepRapFirmware's `PopulateFromCommand`. It sets the parameters the command
mentions and leaves the rest alone, so it composes with setting one explicitly in either order; `Clear()`
starts again from an empty message. Keeping the message a struct is what lets it stay an `ICanMessage`: the
send path serializes the value itself, exactly as it does for the messages CANlib defines with a struct of
their own. The two tables with no message type of their own (M42 and M280, both superseded by
`CanMessageWriteGpio`) are emitted for C++ only, so there is no C# message that could go out under a
malformed CAN id.

Underneath are the two hand-written, letter-keyed pieces the properties call into: `CanGenericWriter`, which
does the packing and the conversion from a `Code`, and `CanGenericParser`, its counterpart, which reads a
value back out. Use those directly when the table is only known at run time; `CanGenericLayout` holds the
offset rules both of them walk.

`ParamDescriptor` itself is not generated: it comes from CANlib's `CanMessageGenericTableFormat.h`, since it
is the type both ends of the link agree on. Its per-type macros are simply unused once the tables are
generated.

## Enums, constants and addresses

The layouts are only half of what has to agree with CANlib. A value that disagrees produces a *well-formed*
message that means something else, which no layout check can see, so these are generated and checked too:

| Schema section | Generated as | Checked against |
| --- | --- | --- |
| `enums` | `CanMessageType`, `CodeResult`, `FirmwareFlashErrorCode`, `HeaterMode`, `HeaterFunction`, `EventType` | `CanId.h`, `GCodeResult.h`, `Duet3Common.h`, `RRF3Common.h` |
| `constantGroups` | `CanId` addresses, masks and shifts | `CanId.h` |
| struct `constants` | members of the generated structs | every CANlib header |

```jsonc
"enums": [
  {
    "name": "GCodeResult",                  // what CANlib calls it, which is what the check looks for
    "csharpName": "CodeResult",             // what DCS calls it
    "cppHeader": "GCodeResult.h",
    "underlyingType": "byte",
    "output": "src/DuetControlServer/Link/Protocol/Shared/CodeResult.g.cs",
    "values": [ { "name": "notFinished", "value": 0, "doc": "..." } ]
  }
]
```

An enum may be `checkOnly` with a `csharpSource`, for one that has to agree with CANlib but is generated
elsewhere: `TemperatureError` and `FilamentSensorStatus` (which DuetAPI calls `FilamentMonitorStatus`) are
part of DuetAPI's public object model, so the checker parses those files and compares their ordinals rather
than relocating a published API. Such an enum adds `csharpNamespace` if a message field is typed as it, since
that is the only way the generated messages can import it; a generated enum lands in the shared namespace
they already import.

`compare-enums.py` and `compare-constants.py` do the comparing, both in both directions, and both understand
the spellings the two sides use for the same thing — CANlib's `enum class` and `NamedEnum` forms, the latter
written on one line or many, implicit enumerator values, an alias of an earlier enumerator and the implicit
values that carry on from it, integer suffixes, digit separators, casts, and a length written as
`sizeof(thatBuffer)`.
Retired message ids are compared too, so that a number CANlib reuses does not quietly contradict the comment
recording that it was spent.

## Known gaps

* `DebugPrint` is declaration-only: the C++ header declares it and CANlib's `CanMessageFormats.cpp` defines
  it. There is no C# equivalent.
* The two `cppPrivate` temperature fields (`CanSensorReport`, `CanHeaterReport`) are excluded from the C++
  probe's `offsetof` checks because they are not accessible from outside the struct; their position is still
  pinned by the struct size and the preceding members.
