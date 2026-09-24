using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading;
using Buzz.MachineInterface;   // IBuzzMachine, IBuzzMachineHost, MachineDecl, ParameterDecl, MasterInfo
using BuzzGUI.Interfaces;      // IBuzz, ISong, IMachine, IParameter, IParameterGroup, ParameterGroupType,
                               // IMachineGUI, IMachineGUIFactory, IMachineGUIHost
using WDE.PedalOsc;            // OscEncoder / OscSender / OscEndpoint - linked from the adjacent pedal-osc repo.

namespace WDE.PedalOscData
{
    /// <summary>
    /// GUI factory. ReBuzz discovers this by reflection over the assembly (no MachineDecl reference
    /// needed) and calls CreateGUI when the machine's parameter window is opened. Pattern lifted
    /// verbatim from Pedal Patcher (PedalPatcher.CMachineGUIFactory).
    /// </summary>
    public class PedalOscDataGUIFactory : IMachineGUIFactory
    {
        public IMachineGUI CreateGUI(IMachineGUIHost host) { return new GUI(); }
    }

    /// <summary>
    /// Control machine ("void Work()") that exports song-global state over OSC: transport, tempo,
    /// beat/bar phase, and the parameter values of a chosen SET of machines. Companion to the Pedal
    /// OSC effect, which exports per-instance audio levels. Both send to the same UDP endpoint; the
    /// receiver merges them by address.
    ///
    /// v2.0 change: the single (Machine, First Param, Params) parameter triple of v1.3 is replaced
    /// by a name-keyed selection of up to 16 machines with an arbitrary subset of each machine's
    /// global parameters, edited in the settings window (GUI.xaml) and persisted in MachineState.
    /// The binding constraint remains the ~1400-byte MTU, so the real gate is the measured bundle
    /// size, not a parameter count.
    /// </summary>
    [MachineDecl(Name = "Pedal OSC Data", ShortName = "OSCData", Author = "WDE",
                 InputCount = 0, OutputCount = 0)]
    public class PedalOscDataMachine : IBuzzMachine, IDisposable
    {
        // ---- wire config (compile-time; matches the Pedal OSC effect) ----
        const int    SendHz        = 125;
        const float  SchemaVersion = 2f;

        const string AddrVersion = "/rebuzz/v";
        const string SongPrefix  = "/rebuzz/song/";
        const string ParamPrefix = "/rebuzz/param/";

        // The bundle must fit one IP frame. Worst case measured at 1132 bytes in v1.x; keep a hair
        // of headroom under the ~1400 MTU. Resolve trims to fit; the GUI meter warns before here.
        const int SafeBundleBytes = 1400;

        // UI affordance the user asked for. The byte budget usually bites first, but a hard machine
        // cap keeps the settings window honest.
        public const int MaxMachines = 16;

        // ---- parameters (>= 1 required or the machine fails to load; Build 11.1) ----
        // Selection is NOT a parameter any more (it is structured + GUI-edited -> MachineState,
        // Build 14.3 case 3). Only Beats/Bar and the destination stay as parameters, precisely
        // because they are the values that benefit from live, GUI-less editing (Build 14.1).

        [ParameterDecl(Name = "Beats/Bar", Description = "Beats per bar, for the bar-phase output.",
                       MinValue = 1, MaxValue = 16, DefValue = 4)]
        public int BeatsPerBar { get; set; } = 4;

        [ParameterDecl(Name = "Dst IP 1", Description = "Destination IP octet 1 (all four 0 = loopback).",
                       MinValue = 0, MaxValue = 254, DefValue = 192)]
        public int DstIp1 { get; set; } = 192;

        [ParameterDecl(Name = "Dst IP 2", Description = "Destination IP octet 2.",
                       MinValue = 0, MaxValue = 254, DefValue = 168)]
        public int DstIp2 { get; set; } = 168;

        [ParameterDecl(Name = "Dst IP 3", Description = "Destination IP octet 3.",
                       MinValue = 0, MaxValue = 254, DefValue = 0)]
        public int DstIp3 { get; set; } = 0;

        [ParameterDecl(Name = "Dst IP 4", Description = "Destination IP octet 4.",
                       MinValue = 0, MaxValue = 254, DefValue = 0)]
        public int DstIp4 { get; set; } = 0;

        [ParameterDecl(Name = "Port +", Description = "Destination port offset from 9000.",
                       MinValue = 0, MaxValue = 127, DefValue = 0)]
        public int PortOffset { get; set; } = 0;

        // ------------------------------------------------------------------
        // Transport frame ring - unchanged from v1.3. Published by the audio thread (Work),
        // consumed by the sender. Pre-allocated, lock-free, whole frame stays consistent.
        // ------------------------------------------------------------------
        struct TransportFrame
        {
            public float BeatPhase;
            public float BarPhase;
            public float Bpm;
            public float Playing;
            public float BeatsPerBar;
        }

        const int SlotCount = 4;
        readonly TransportFrame[] _slots = new TransportFrame[SlotCount];
        volatile int _newest = 0;

        // ------------------------------------------------------------------
        // Selection model.
        //
        // The AUTHORITATIVE selection is a name-keyed list (machine name -> chosen param names),
        // edited on the UI thread and published to the sender thread by a volatile snapshot swap -
        // the same publication discipline the exports and name arrays already use. Index keying was
        // rejected: Song.Machines order is not stable across save/load or add/remove, so a persisted
        // index-keyed list would silently point at the wrong machines after any reorder.
        // ------------------------------------------------------------------
        sealed class SelEntry
        {
            public string Machine = "";
            public string[] Params = Array.Empty<string>();
        }

        // Immutable snapshot; swapped wholesale. Readers (sender thread) always see a complete array.
        volatile SelEntry[] _selection = Array.Empty<SelEntry>();
        volatile int _selectionEpoch = 0;   // bumped on every edit and on load

        // ------------------------------------------------------------------
        // Resolved exports (sender thread builds; hot path reads cached refs).
        // ------------------------------------------------------------------
        sealed class Export
        {
            public IParameter Param = null!;
            public string Address = "";
            public float Min;
            public float Span;
        }

        volatile Export[] _exports = Array.Empty<Export>();

        int _resolvedEpoch = -1;
        int _resolveTickCounter = 0;
        volatile int _lastBundleBytes = 0;     // measured size of the last built bundle (for the GUI)
        volatile int _droppedToFit = 0;        // params trimmed by the byte cap at last resolve
        string _lastLoggedList = "";

        readonly IBuzzMachineHost host;

        Thread? _sender;
        volatile bool _running;
        readonly OscSender _osc = new OscSender();

        // MachineState restore is deferred to ImportFinished (graph not assembled at setter time).
        byte[]? _pendingLoad;

        public PedalOscDataMachine(IBuzzMachineHost host)
        {
            this.host = host;

            _running = true;
            _sender = new Thread(SenderLoop) { IsBackground = true, Name = "PedalOscDataSender" };
            _sender.Start();
        }

        // ==================================================================
        // AUDIO THREAD - unchanged from v1.3. Transport maths only: no allocation, no locks, no I/O,
        // no parameter enumeration.
        // ==================================================================
        public void Work()
        {
            float beatPhase = 0f, barPhase = 0f, bpm = 0f, playing = 0f;
            int beatsPerBar = BeatsPerBar < 1 ? 1 : BeatsPerBar;

            MasterInfo mi = host.MasterInfo;
            if (mi != null && mi.TicksPerBeat > 0 && mi.SamplesPerTick > 0)
            {
                bpm = mi.BeatsPerMin;

                int tick = 0;
                IBuzz? buzz = host.Machine?.Graph?.Buzz;
                if (buzz != null)
                {
                    playing = buzz.Playing ? 1f : 0f;
                    ISong? song = buzz.Song;
                    if (song != null) tick = song.PlayPosition;
                }

                float posInTick = (float)mi.PosInTick / mi.SamplesPerTick;

                int tpb = mi.TicksPerBeat;
                int tickInBeat = ((tick % tpb) + tpb) % tpb;
                beatPhase = (tickInBeat + posInTick) / tpb;

                int ticksPerBar = tpb * beatsPerBar;
                int tickInBar = ((tick % ticksPerBar) + ticksPerBar) % ticksPerBar;
                barPhase = (tickInBar + posInTick) / ticksPerBar;
            }

            int next = (_newest + 1) & (SlotCount - 1);
            _slots[next].BeatPhase   = beatPhase;
            _slots[next].BarPhase    = barPhase;
            _slots[next].Bpm         = bpm;
            _slots[next].Playing     = playing;
            _slots[next].BeatsPerBar = beatsPerBar;
            _newest = next;
        }

        // ==================================================================
        // SENDER THREAD. Re-resolves on selection change (epoch) and periodically (~2s), polls cached
        // refs, builds one bundle, sends one packet. All I/O here.
        // ==================================================================
        void SenderLoop()
        {
            int periodMs = Math.Max(1, 1000 / SendHz);
            var msgs = new List<(string, float)>(8 + 64);

            while (_running)
            {
                _osc.Retarget(OscEndpoint.Host(DstIp1, DstIp2, DstIp3, DstIp4),
                              OscEndpoint.Port(PortOffset));

                int epoch = _selectionEpoch;
                if (epoch != _resolvedEpoch || (++_resolveTickCounter * periodMs) >= 2000)
                {
                    _resolveTickCounter = 0;
                    ResolveSelection(epoch);
                }

                TransportFrame f = _slots[_newest];

                msgs.Clear();
                msgs.Add((AddrVersion, SchemaVersion));
                msgs.Add((SongPrefix + "beat", f.BeatPhase));
                msgs.Add((SongPrefix + "bar", f.BarPhase));
                msgs.Add((SongPrefix + "bpm", f.Bpm));
                msgs.Add((SongPrefix + "playing", f.Playing));
                msgs.Add((SongPrefix + "beatsperbar", f.BeatsPerBar));

                Export[] exports = _exports;
                for (int i = 0; i < exports.Length; i++)
                {
                    try
                    {
                        int raw = exports[i].Param.GetValue(0);   // hot: ConcurrentDictionary read
                        float norm = (raw - exports[i].Min) / exports[i].Span;
                        if (norm < 0f) norm = 0f; else if (norm > 1f) norm = 1f;
                        msgs.Add((exports[i].Address, norm));
                    }
                    catch { /* machine removed mid-poll; next resolve drops it */ }
                }

                byte[] pkt = OscEncoder.EncodeBundle(msgs.ToArray());
                _osc.Send(pkt, pkt.Length);

                Thread.Sleep(periodMs);
            }
        }

        // ==================================================================
        // COLD PATH - sender thread only. Walks up to 16 machines' ParameterGroups (each allocates),
        // so it runs at ~0.5 Hz and caches. Resolves the name-keyed selection against the live graph,
        // builds addresses, and trims from the end until the encoded bundle fits SafeBundleBytes.
        // ==================================================================
        void ResolveSelection(int epoch)
        {
            _resolvedEpoch = epoch;

            try
            {
                ISong? song = host.Machine?.Graph?.Buzz?.Song;
                SelEntry[] sel = _selection;
                if (song == null || sel.Length == 0)
                {
                    _exports = Array.Empty<Export>();
                    _lastBundleBytes = MeasureBundle(Array.Empty<string>());
                    _droppedToFit = 0;
                    return;
                }

                var machines = song.Machines;              // allocates - cold path only

                // Index machines by name for O(1) lookup. Names are unique in Buzz.
                var byName = new Dictionary<string, IMachine>(machines.Count, StringComparer.Ordinal);
                for (int i = 0; i < machines.Count; i++) byName[machines[i].Name] = machines[i];

                var addrSeen = new HashSet<string>(StringComparer.Ordinal);
                var built = new List<Export>();

                foreach (SelEntry e in sel)
                {
                    if (!byName.TryGetValue(e.Machine, out IMachine? target) || target == null)
                        continue;                          // machine gone since save - skip

                    IParameterGroup? global = null;
                    foreach (var g in target.ParameterGroups)   // allocates - cold path only
                        if (g.Type == ParameterGroupType.Global) { global = g; break; }
                    if (global == null) continue;

                    string mName = Sanitise(target.Name);

                    // Resolve chosen params by name against this machine's global group.
                    var pByName = new Dictionary<string, IParameter>(StringComparer.Ordinal);
                    foreach (var p in global.Parameters)
                        if (!pByName.ContainsKey(p.Name)) pByName[p.Name] = p;

                    foreach (string pn in e.Params)
                    {
                        if (!pByName.TryGetValue(pn, out IParameter? p) || p == null) continue;
                        if (p.Type == ParameterType.Internal) continue;

                        float span = p.MaxValue - p.MinValue;
                        if (span <= 0f) continue;

                        string baseName = Sanitise(p.Name);
                        string name = baseName;
                        string addr = ParamPrefix + mName + "/" + name;
                        int suffix = 2;
                        while (!addrSeen.Add(addr))         // keep addresses globally unique
                        {
                            name = baseName + "_" + suffix++;
                            addr = ParamPrefix + mName + "/" + name;
                        }

                        built.Add(new Export { Param = p, Address = addr, Min = p.MinValue, Span = span });
                    }
                }

                // Trim from the end until the whole bundle fits one frame. Continuous values self-heal
                // under last-writer-wins, but we keep the single-bundle-per-frame invariant here and
                // let the GUI meter stop the user before it ever comes to trimming.
                int dropped = 0;
                var addrs = new List<string>(built.Count);
                foreach (var e in built) addrs.Add(e.Address);
                while (built.Count > 0 && MeasureBundle(addrs) > SafeBundleBytes)
                {
                    built.RemoveAt(built.Count - 1);
                    addrs.RemoveAt(addrs.Count - 1);
                    dropped++;
                }

                _exports = built.ToArray();
                _lastBundleBytes = MeasureBundle(addrs);
                _droppedToFit = dropped;
                LogOnce(ref _lastLoggedList,
                    $"Pedal OSC Data - exporting {built.Count} params from {sel.Length} machine(s), "
                    + $"{_lastBundleBytes}/{SafeBundleBytes} bytes"
                    + (dropped > 0 ? $" ({dropped} dropped to fit)" : ""));
            }
            catch (Exception ex)
            {
                _exports = Array.Empty<Export>();
                LogOnce(ref _lastLoggedList, "Pedal OSC Data - resolve failed: " + ex.Message);
            }
        }

        // Exact bundle size via the canonical encoder (drift-proof). song block + the given param
        // addresses, dummy values. Cheap enough for 0.5 Hz resolve and UI-rate metering.
        int MeasureBundle(IReadOnlyList<string> paramAddrs)
        {
            var probe = new List<(string, float)>(6 + paramAddrs.Count)
            {
                (AddrVersion, SchemaVersion),
                (SongPrefix + "beat", 0f),
                (SongPrefix + "bar", 0f),
                (SongPrefix + "bpm", 0f),
                (SongPrefix + "playing", 0f),
                (SongPrefix + "beatsperbar", 0f),
            };
            for (int i = 0; i < paramAddrs.Count; i++) probe.Add((paramAddrs[i], 0f));
            try { return OscEncoder.EncodeBundle(probe.ToArray()).Length; }
            catch { return 0; }
        }

        // ==================================================================
        // GUI-facing API. All called on the UI thread. Reads walk the live graph directly (the GUI is
        // not the audio thread, so cold walks are fine); writes rebuild the selection snapshot and
        // bump the epoch so the sender re-resolves.
        // ==================================================================

        public int MaxBundleBytesPublic => SafeBundleBytes;
        public int LastBundleBytes => _lastBundleBytes;
        public int DroppedToFit => _droppedToFit;

        /// <summary>
        /// Natural alpha-numeric order: runs of digits compare by numeric value (so "MX2"
        /// sorts before "MX10", not after), runs of letters compare case-insensitively.
        /// Pure managed - no interop - so the machine stays a single dependency-free .dll.
        /// </summary>
        sealed class NaturalComparer : IComparer<string>
        {
            public static readonly NaturalComparer Instance = new NaturalComparer();

            public int Compare(string? a, string? b)
            {
                if (a == null) return b == null ? 0 : -1;
                if (b == null) return 1;

                int ia = 0, ib = 0;
                while (ia < a.Length && ib < b.Length)
                {
                    if (char.IsDigit(a[ia]) && char.IsDigit(b[ib]))
                    {
                        // Measure each digit run, then compare by value (ignoring leading zeros).
                        int sa = ia; while (ia < a.Length && char.IsDigit(a[ia])) ia++;
                        int sb = ib; while (ib < b.Length && char.IsDigit(b[ib])) ib++;

                        int za = sa; while (za < ia - 1 && a[za] == '0') za++;
                        int zb = sb; while (zb < ib - 1 && b[zb] == '0') zb++;

                        int la = ia - za, lb = ib - zb;
                        if (la != lb) return la - lb;                    // more significant digits => larger
                        for (int k = 0; k < la; k++)
                        {
                            int d = a[za + k] - b[zb + k];
                            if (d != 0) return d;
                        }
                        // Equal value: fewer leading zeros first, for a stable order.
                        int d0 = (ia - sa) - (ib - sb);
                        if (d0 != 0) return d0;
                    }
                    else
                    {
                        int d = char.ToUpperInvariant(a[ia]) - char.ToUpperInvariant(b[ib]);
                        if (d != 0) return d;
                        ia++; ib++;
                    }
                }
                return (a.Length - ia) - (b.Length - ib);               // shorter string first
            }
        }

        /// <summary>All machine names in the song, alpha-numerically ordered, excluding this machine itself.</summary>
        public string[] GetSongMachineNames()
        {
            try
            {
                ISong? song = host.Machine?.Graph?.Buzz?.Song;
                string? self = host.Machine?.Name;
                if (song == null) return Array.Empty<string>();
                var ms = song.Machines;
                var list = new List<string>(ms.Count);
                foreach (var m in ms) if (m.Name != self) list.Add(m.Name);
                list.Sort(NaturalComparer.Instance);   // alpha-numeric order for the "Machines in song" list
                return list.ToArray();
            }
            catch { return Array.Empty<string>(); }
        }

        /// <summary>Exportable global parameter names of a machine (Internal / zero-span excluded).</summary>
        public string[] GetGlobalParamNames(string machineName)
        {
            try
            {
                ISong? song = host.Machine?.Graph?.Buzz?.Song;
                if (song == null) return Array.Empty<string>();
                foreach (var m in song.Machines)
                {
                    if (m.Name != machineName) continue;
                    foreach (var g in m.ParameterGroups)
                    {
                        if (g.Type != ParameterGroupType.Global) continue;
                        var list = new List<string>(g.Parameters.Count);
                        foreach (var p in g.Parameters)
                        {
                            if (p.Type == ParameterType.Internal) continue;
                            if (p.MaxValue - p.MinValue <= 0) continue;
                            list.Add(p.Name);
                        }
                        return list.ToArray();
                    }
                }
            }
            catch { }
            return Array.Empty<string>();
        }

        public bool IsMachineIncluded(string machineName)
        {
            foreach (var e in _selection) if (e.Machine == machineName) return true;
            return false;
        }

        public int SelectedMachineCount => _selection.Length;

        public int SelectedParamCount
        {
            get { int n = 0; foreach (var e in _selection) n += e.Params.Length; return n; }
        }

        public string[] GetSelectedParams(string machineName)
        {
            foreach (var e in _selection)
                if (e.Machine == machineName) return (string[])e.Params.Clone();
            return Array.Empty<string>();
        }

        public bool IsParamSelected(string machineName, string paramName)
        {
            foreach (var e in _selection)
                if (e.Machine == machineName)
                    foreach (var p in e.Params) if (p == paramName) return true;
            return false;
        }

        /// <summary>Estimate the bundle size for the CURRENT selection (address math only, no graph
        /// walk) so the meter can update live as boxes are ticked - even before the next resolve.</summary>
        public int EstimateBundleBytes()
        {
            var seen = new HashSet<string>(StringComparer.Ordinal);
            var addrs = new List<string>();
            foreach (var e in _selection)
            {
                string mName = Sanitise(e.Machine);
                foreach (var pn in e.Params)
                {
                    string baseName = Sanitise(pn);
                    string name = baseName, addr = ParamPrefix + mName + "/" + name;
                    int suffix = 2;
                    while (!seen.Add(addr)) { name = baseName + "_" + suffix++; addr = ParamPrefix + mName + "/" + name; }
                    addrs.Add(addr);
                }
            }
            return MeasureBundle(addrs);
        }

        public void SetMachineIncluded(string machineName, bool included)
        {
            var cur = new List<SelEntry>(_selection);
            int idx = cur.FindIndex(e => e.Machine == machineName);
            if (included && idx < 0)
            {
                if (cur.Count >= MaxMachines) return;          // honour the machine cap
                cur.Add(new SelEntry { Machine = machineName, Params = Array.Empty<string>() });
            }
            else if (!included && idx >= 0)
            {
                cur.RemoveAt(idx);
            }
            else return;
            Publish(cur);
        }

        public void SetParamSelected(string machineName, string paramName, bool selected)
        {
            var cur = new List<SelEntry>(_selection);
            int idx = cur.FindIndex(e => e.Machine == machineName);
            if (idx < 0)
            {
                if (!selected) return;
                if (cur.Count >= MaxMachines) return;
                cur.Add(new SelEntry { Machine = machineName, Params = new[] { paramName } });
                Publish(cur);
                return;
            }

            var ps = new List<string>(cur[idx].Params);
            bool has = ps.Contains(paramName);
            if (selected && !has) ps.Add(paramName);
            else if (!selected && has) ps.Remove(paramName);
            else return;
            cur[idx] = new SelEntry { Machine = machineName, Params = ps.ToArray() };
            Publish(cur);
        }

        public void SetAllParams(string machineName, bool selected)
        {
            var cur = new List<SelEntry>(_selection);
            int idx = cur.FindIndex(e => e.Machine == machineName);
            if (!selected)
            {
                if (idx < 0) return;
                cur[idx] = new SelEntry { Machine = machineName, Params = Array.Empty<string>() };
                Publish(cur);
                return;
            }
            string[] all = GetGlobalParamNames(machineName);
            if (idx < 0)
            {
                if (cur.Count >= MaxMachines) return;
                cur.Add(new SelEntry { Machine = machineName, Params = all });
            }
            else cur[idx] = new SelEntry { Machine = machineName, Params = all };
            Publish(cur);
        }

        void Publish(List<SelEntry> next)
        {
            _selection = next.ToArray();
            _selectionEpoch++;
        }

        // ==================================================================
        // Persistence. MachineState is XML-serialized by ReBuzz; we hand-roll a versioned byte[] into
        // it (Patcher pattern). Restore is deferred to ImportFinished so the graph exists and machine
        // names resolve; the name map reconciles load-time renames.
        // ==================================================================
        public class StateData
        {
            public const byte CurrentVersion = 1;
            public byte Version = CurrentVersion;
            public byte[]? Data;
        }

        public StateData MachineState
        {
            get
            {
                using var ms = new MemoryStream();
                using var w = new BinaryWriter(ms);
                w.Write(StateData.CurrentVersion);
                SelEntry[] sel = _selection;
                w.Write(sel.Length);
                foreach (var e in sel)
                {
                    w.Write(e.Machine ?? "");
                    w.Write(e.Params.Length);
                    foreach (var p in e.Params) w.Write(p ?? "");
                }
                return new StateData { Data = ms.ToArray() };
            }
            set { _pendingLoad = value?.Data; }
        }

        public void ImportFinished(IDictionary<string, string> machineNameMap)
        {
            if (_pendingLoad == null) return;
            try
            {
                using var ms = new MemoryStream(_pendingLoad);
                using var r = new BinaryReader(ms);
                byte version = r.ReadByte();
                int mc = r.ReadInt32();
                var list = new List<SelEntry>(mc);
                for (int i = 0; i < mc; i++)
                {
                    string mn = r.ReadString();
                    if (machineNameMap != null && machineNameMap.TryGetValue(mn, out string? mapped) && mapped != null)
                        mn = mapped;                       // reconcile a load-time rename
                    int pc = r.ReadInt32();
                    var ps = new string[pc];
                    for (int p = 0; p < pc; p++) ps[p] = r.ReadString();
                    list.Add(new SelEntry { Machine = mn, Params = ps });
                }
                _selection = list.ToArray();
                _selectionEpoch++;                          // trigger a resolve on the sender thread
            }
            catch (Exception ex)
            {
                LogOnce(ref _lastLoggedList, "Pedal OSC Data - load failed: " + ex.Message);
            }
            finally { _pendingLoad = null; }
        }

        // ==================================================================
        // Helpers.
        // ==================================================================
        void LogOnce(ref string last, string line)
        {
            try
            {
                if (line == last) return;
                last = line;
                host.Machine?.Graph?.Buzz?.DCWriteLine(line);
            }
            catch { }
        }

        /// <summary>Fold a string to a valid OSC address element: [a-z0-9_], everything else '_'.</summary>
        static string Sanitise(string s)
        {
            if (string.IsNullOrEmpty(s)) return "unnamed";
            var sb = new StringBuilder(s.Length);
            foreach (char c in s)
            {
                if (c >= 'a' && c <= 'z') sb.Append(c);
                else if (c >= 'A' && c <= 'Z') sb.Append((char)(c + 32));
                else if (c >= '0' && c <= '9') sb.Append(c);
                else sb.Append('_');
            }
            return sb.Length == 0 ? "unnamed" : sb.ToString();
        }

        public void Dispose()
        {
            _running = false;
            try { _sender?.Join(200); } catch { }
            _osc.Dispose();
            _exports = Array.Empty<Export>();
        }
    }
}
