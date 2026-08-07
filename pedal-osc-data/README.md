# Pedal OSC Data

A ReBuzz **control machine** that exports song-global state over **OSC/UDP**:
transport, tempo, beat and bar phase, and the parameter values of a chosen
**set of machines**.

It is the "master" half of a ReBuzz → real-time video bridge. Its companion,
[**pedal-osc**](https://github.com/thepedal/pedal-osc), is an *effect* that taps
audio levels. The two are independent — neither requires the other at runtime —
and both send to the same UDP endpoint, where the receiver merges them by OSC
address.

Because it knows the sequencer's grid rather than inferring it from a waveform,
visuals driven by this are **locked to the beat**, not merely reacting to
loudness.

## What's new in v2.0

v1.3 exported a single contiguous slice of one machine's parameters, selected by
three rack parameters (`Machine`, `First Param`, `Params`) and a Debug-Console
spelunk to find indices. v2.0 replaces that with a **settings window**: pick up
to **16 machines** and an **arbitrary subset** of each one's global parameters
with checkboxes. The old selection parameters are gone; the window is the whole
selection UI.

The selection is stored in **MachineState** (keyed by machine *name*, so it
survives machines being reordered across save/load) and restored in
`ImportFinished` once the song graph exists. Destination and `Beats/Bar` remain
rack parameters — they are the values that benefit from live, GUI-less editing.

## What it exports

Schema **v2**, one OSC bundle per send (~125/sec), unchanged on the wire:

| Address | Value |
|---|---|
| `/rebuzz/v` | schema version (`2`) |
| `/rebuzz/song/beat` | phase within the beat, 0..1 |
| `/rebuzz/song/bar` | phase within the bar, 0..1 |
| `/rebuzz/song/bpm` | tempo |
| `/rebuzz/song/playing` | 1 = running, 0 = stopped |
| `/rebuzz/song/beatsperbar` | from the Beats/Bar parameter |
| `/rebuzz/param/<machine>/<param>` | parameter value, normalised 0..1 |

Machine and parameter names are lowercased and folded to `[a-z0-9_]`. Duplicate
addresses get a `_2`, `_3` suffix. `playing == 0` means **hold**, not reset —
phase freezes on stop by design.

## The settings window

Open the machine's parameter window to get a master/detail view:

- **Left — machines in song.** A checkbox includes a machine; the number shows
  how many of its params are selected. Up to 16 machines.
- **Right — the selected machine's global parameters.** Individual checkboxes,
  a search box, and All / None. Internal-type and zero-range params are hidden.
- **Bottom — a live, *measured* byte meter.** The binding constraint has always
  been the ~1400-byte packet MTU, not a parameter count — and with several
  machines the machine name sits in every address, so bytes are what actually
  runs out. The meter shows the real encoded bundle size (green → amber past
  1200 → red at the frame limit) and refuses a tick that would overflow the
  frame. As a backstop, the resolver also trims from the end to guarantee the
  packet fits.

Because the byte budget bites first, expect roughly 20–24 short-named params
across your chosen machines in a single frame — the meter tells you the exact
figure for your selection.

## Parameters (rack)

- **Beats/Bar** (1–16, default 4) — bar length for the bar-phase output.
- **Dst IP 1–4** (octets; default **192.168.0.0**; all four zero = loopback) and
  **Port +** (offset from 9000) — destination, shared with pedal-osc. Saves with
  the song, editable live. Point both machines at the same address to drive one
  receiver; set the last octet(s) to your receiver's LAN address.

## Build & deploy

Requires the .NET 10 SDK and a ReBuzz install providing `ReBuzz.dll` +
`BuzzGUI.Interfaces.dll`. **This project links `OscEncoder.cs` and
`OscConfig.cs` from the adjacent `pedal-osc` repo** (single source of truth for
the wire format), so it does not build from a standalone clone — clone
`pedal-osc` alongside, or pass `-p:PedalOscDir=<path>`.

```powershell
dotnet build .\pedal-osc-data.csproj -c Release
```

The build writes `Pedal OSC Data.NET.dll` into `%BuzzDir%\Gear\Generators`
(control machines are generators internally). Restart ReBuzz to pick up a newly
added machine.

## Trying it

```bash
cd receiver
pip install -r requirements.txt
python oscdump.py   # binds 0.0.0.0, so LAN senders are received
```

Add Pedal OSC Data to a song, play, and the `/rebuzz/song/...` block appears
immediately. Open the settings window, tick a machine and some of its params,
and the matching `/rebuzz/param/...` addresses appear within a second or two.

## Design notes

- `void Work()` (the control-machine signature) does **transport maths only** —
  it is on the audio thread. Selection lives off it entirely.
- Parameter enumeration happens on the **sender thread** (`Song.Machines` and
  `ParameterGroups` allocate on every access); resolved `IParameter` references
  are cached and refreshed on selection change or ~every 2 s.
- Reading a cached `IParameter.GetValue(track)` hits a `ConcurrentDictionary`,
  so the export never touches the audio thread.
- The settings window edits the machine's selection through method calls; the
  new selection is published to the sender thread by a volatile snapshot swap
  and picked up on the next resolve — the same discipline the machine already
  uses for its cached exports.

## Licence

GPL-3.0. See `LICENSE`.
