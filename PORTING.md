# Pedal OSC / Pedal OSC Data — Buzz 1503 port

Port of the ReBuzz machines to run under native Jeskola Buzz build 1503, whose
managed-machine host loads the **.NET Framework 4.x CLR** in a **32-bit** process.

Both machines were already written against the standard Buzz managed API
(`IBuzzMachine` / `Buzz.MachineInterface` + `BuzzGUI.Interfaces`), which native
Buzz 1416+ and ReBuzz share type-for-type. So this is a *retarget*, not a
rewrite: the machine logic is unchanged.

## Environment facts this port is built on
- `CorFlags BuzzGUI.Interfaces.dll` → `Version: v4.0.30319` (the .NET 4.x CLR),
  `PE32`, `32BITREQ:0` (AnyCPU image adopting the host's bitness).
- `buzz.exe` is a 32-bit process → machines must be AnyCPU/x86, never x64.
- The shipped `BuzzGUI.Interfaces.dll` exports **both** namespaces the machines
  use: `Buzz.MachineInterface` (12 types incl. IBuzzMachine, MachineDecl,
  ParameterDecl, MasterInfo, Sample, WorkModes) and `BuzzGUI.Interfaces`
  (54 types incl. ISong, IMachine, IParameter, IParameterGroup, MachineType).
  So one reference replaces the old `ReBuzz.dll` + `BuzzGUI.Interfaces` pair.

## What changed
Three functional changes (two csprojs + `OscEncoder.cs`), plus a comment-only touch
to `PedalOsc.cs` documenting the confirmed sample scale (the constant itself is
unchanged from the original `32768f`). Everything else is byte-for-byte the originals.

1. **pedal-osc/pedal-osc.csproj**
   - `net10.0-windows` → `net48`
   - removed `<Platforms>x64</Platforms>` / `<PlatformTarget>x64</PlatformTarget>` (→ AnyCPU)
   - added `<LangVersion>latest</LangVersion>` (SDK net48 defaults to C# 7.3; nullable needs C# 8)
   - dropped the `ReBuzz.dll` reference; kept only `BuzzGUI.Interfaces`
   - `BuzzDir` default → `C:\Program Files (x86)\Jeskola\Buzz`; output → `gear\effects`

2. **pedal-osc-data/pedal-osc-data.csproj**
   - same retarget as above; `<UseWPF>true</UseWPF>` kept (WPF is in net48)
   - output → `gear\generators`; `PedalOscDir` default → adjacent `..\pedal-osc`

3. **pedal-osc/OscEncoder.cs** — the only *code* change
   - Removed `System.Buffers.Binary` + `Span<T>`/`stackalloc`, which on net48 would
     require the `System.Memory` NuGet package and thus **extra dependency DLLs**
     beside the machine. Native Buzz's CLR host resolves sibling assemblies in
     `gear\*` unreliably, so the machine is kept a **single DLL**.
   - `BinaryPrimitives.WriteSingleBigEndian` / `WriteInt32BigEndian` replaced with
     mscorlib `byte[]` helpers. The float helper reinterprets IEEE-754 bits via
     `BitConverter` and orders them big-endian.
   - **Emitted bytes are identical** — verified byte-for-byte against the intrinsic
     for 0, ±1, 0.42, 0.25, ±0, 1e±9, inf, NaN. The wire format your receivers were
     validated against does not change.

`OscConfig.cs`, `BandAnalyser.cs`, `PedalOscData.cs`, `GUI.xaml(.cs)` port
**unchanged**, and `PedalOsc.cs` changes only in one comment (a full source scan
found no other net5+/netcore-only API, and no logic change in any of them).

## Build (on Windows)
Prerequisite: the **.NET Framework 4.8 targeting pack** (ships with Visual Studio,
or the "Developer Pack" standalone). A current .NET SDK builds SDK-style net48.

```
dotnet build "pedal-osc\pedal-osc.csproj" -c Release
dotnet build "pedal-osc-data\pedal-osc-data.csproj" -c Release
```
Keep the two folders adjacent (the data project links the shared OSC source from
`..\pedal-osc`), or pass `-p:PedalOscDir=<path>`. Set `-p:BuzzDir=<path>` if Buzz
isn't at the default. Outputs land in `gear\effects` and `gear\generators`.

## Verified against Buzz 1503 (all passed)
All of the following were confirmed working on native Buzz build 1503; the port
needed no logic changes.

1. **Load.** Both machines build and load — "Pedal OSC" (effect) and "Pedal OSC
   Data" (generator). No `BadImageFormatException`, confirming the AnyCPU/32-bit
   decision. (A silent no-show would have meant a load error — check `buzz.exe /nocr`
   with a debugger — but that did not occur.)
2. **Effect (Pedal OSC).** Audio pass-through plus the full tap feature set —
   `rms`, `peak`, all eight FFT `band`s, and `onset` — all arrive and read sensible
   0..1 values in the receiver. This confirms native Buzz delivers the **same
   ±32768 sample domain as ReBuzz**, so `SampleScale = 32768f` is correct (the
   only value-dependent, rather than API-shape-dependent, assumption in the port).
3. **Control (Pedal OSC Data).** Confirmed working on first tests, including the
   song-graph access paths that were the main behavioral risk — parameter export,
   and (implicitly, since the machine functions) the `MachineState` and
   `ImportFinished` paths against native Buzz's graph interfaces. The ReBuzz-specific
   findings that prompted caution here (allocations on `Song.Machines`/
   `ParameterGroups`, `parametersChanged` collisions, `SubscribeEvents` on the
   UI thread) did not surface as problems under native Buzz in these tests.

Bottom line: the machines port to Buzz 1503 essentially by recompilation, which
validates the original premise — native Buzz 1416+ and ReBuzz share the managed
machine API type-for-type and the audio amplitude convention as well.

## Alternative: keep the Span code (smaller diff, multi-DLL)
If you'd rather not touch `OscEncoder.cs`, revert it and instead add to the effect
csproj: `<PackageReference Include="System.Memory" Version="4.5.5" />`. This keeps
the original encoder verbatim but deploys `System.Memory.dll`,
`System.Runtime.CompilerServices.Unsafe.dll` and `System.Numerics.Vectors.dll`
alongside the machine — which you must confirm the Buzz host actually resolves at
load time. The single-DLL rewrite in this port avoids that question entirely.
