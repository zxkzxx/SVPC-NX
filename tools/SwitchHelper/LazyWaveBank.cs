using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using Microsoft.Xna.Framework.Audio;
using StardewModdingAPI;
using StardewValley;

namespace SvpcSwitchHelper
{
    internal static class LazyWaveBank
    {
        private const int BgmThresholdBytes = 256 * 1024;
        private const int MaxLoadedBgm = 8;

        private sealed class TrackMeta
        {
            public int Format;
            public long AbsOffset;
            public int Length;
            public int LoopStart;
            public int LoopLength;
        }

        private sealed class LazyBankState
        {
            public WaveBank Bank;
            public string FilePath;
            public SoundEffect[] Sounds;
            public Dictionary<int, TrackMeta> LazyTracks = new Dictionary<int, TrackMeta>();
        }

        private static readonly object SyncLock = new object();
        private static readonly Dictionary<WaveBank, LazyBankState> Banks = new Dictionary<WaveBank, LazyBankState>();
        private static readonly LinkedList<(LazyBankState Bank, int TrackIndex)> Lru = new LinkedList<(LazyBankState, int)>();

        private static IMonitor _monitor;
        private static bool _installed;
        private static int _reloadLogCount;

        // Cached reflection handles
        private static FieldInfo _wbSoundsField;
        private static FieldInfo _wbFileNameField;
        private static MethodInfo _wbDecodeFormatMethod;
        private static ConstructorInfo _seInternalCtor;

        private static FieldInfo _sbWrapperInnerField;
        private static FieldInfo _sbWaveBanksField;
        private static FieldInfo _sbWaveBankNamesField;
        private static FieldInfo _sbAudioEngineField;
        private static FieldInfo _engineWavebanksField;

        private static FieldInfo _cueWrapperCueField;
        private static FieldInfo _cueXactSoundsField;
        private static FieldInfo _cueDefSoundsField;

        private static FieldInfo _xsComplexField;
        private static FieldInfo _xsSoundClipsField;
        private static FieldInfo _xsSoundBankField;
        private static FieldInfo _xsWaveBankIndexField;
        private static FieldInfo _xsTrackIndexField;

        private static FieldInfo _clipEventsField;
        private static Type _playWaveEventType;
        private static FieldInfo _pweVariantsField;
        private static FieldInfo _pwvSoundBankField;
        private static FieldInfo _pwvWaveBankField;
        private static FieldInfo _pwvTrackField;

        public static void Install(IMonitor monitor, string ignoredId) => Install(monitor);

        public static void Install(IMonitor monitor)
        {
            _monitor = monitor;
            if (_installed)
            {
                EnsureSoundBankWrapped();
                return;
            }

            try
            {
                if (!InitReflection())
                {
                    _monitor?.Log("[LazyXWB] Reflection init failed, staying resident.", LogLevel.Warn);
                    return;
                }

                int totalEvicted = 0;
                long totalBytes = 0;

                EvictBank(Game1.waveBank, ref totalEvicted, ref totalBytes);
                EvictBank(Game1.waveBank1_4, ref totalEvicted, ref totalBytes);

                if (totalEvicted == 0)
                {
                    _monitor?.Log("[LazyXWB] No BGM tracks evicted.", LogLevel.Info);
                    return;
                }

                EnsureSoundBankWrapped();
                _installed = true;

                long mb = totalBytes / (1024L * 1024L);
                _monitor?.Log($"[LazyXWB] Active (Proxy)! Evicted {totalEvicted} BGM tracks ({mb} MB raw ADPCM) for on-demand LRU({MaxLoadedBgm}).", LogLevel.Info);
            }
            catch (Exception ex)
            {
                _monitor?.Log($"[LazyXWB] Install error: {ex}", LogLevel.Error);
            }
        }

        public static void EnsureSoundBankWrapped()
        {
            try
            {
                if (Game1.soundBank != null && !(Game1.soundBank is LazySoundBank))
                {
                    Game1.soundBank = new LazySoundBank(Game1.soundBank);
                    _monitor?.Log("[LazyXWB] Wrapped Game1.soundBank with LazySoundBank.", LogLevel.Info);
                }
            }
            catch (Exception ex)
            {
                _monitor?.Log($"[LazyXWB] Wrap error: {ex.Message}", LogLevel.Warn);
            }
        }

        private static bool InitReflection()
        {
            const BindingFlags anyInst = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
            const BindingFlags anyAll = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;

            var wbType = typeof(WaveBank);
            _wbSoundsField = wbType.GetField("_sounds", anyInst);
            _wbFileNameField = wbType.GetField("_waveBankFileName", anyInst);
            foreach (var m in wbType.GetMethods(anyAll))
            {
                if (m.Name == "DecodeFormat")
                {
                    var ps = m.GetParameters();
                    if (ps.Length == 6 && ps[0].ParameterType == typeof(int) && ps[1].ParameterType.IsByRef)
                    {
                        _wbDecodeFormatMethod = m;
                        break;
                    }
                }
            }

            foreach (var ctor in typeof(SoundEffect).GetConstructors(anyInst))
            {
                var ps = ctor.GetParameters();
                if (ps.Length == 7 && ps[0].ParameterType.Name == "MiniFormatTag" && ps[1].ParameterType == typeof(byte[]))
                {
                    _seInternalCtor = ctor;
                    break;
                }
            }

            _sbWrapperInnerField = typeof(SoundBankWrapper).GetField("soundBank", anyInst);
            _sbWaveBanksField = typeof(SoundBank).GetField("_waveBanks", anyInst);
            _sbWaveBankNamesField = typeof(SoundBank).GetField("_waveBankNames", anyInst);
            _sbAudioEngineField = typeof(SoundBank).GetField("_audioengine", anyInst);
            _engineWavebanksField = typeof(AudioEngine).GetField("Wavebanks", anyInst);

            _cueWrapperCueField = typeof(CueWrapper).GetField("cue", anyInst);
            _cueXactSoundsField = typeof(Cue).GetField("_xactSounds", anyInst);

            foreach (var f in typeof(CueDefinition).GetFields(anyInst))
            {
                if (typeof(IEnumerable).IsAssignableFrom(f.FieldType) && f.FieldType != typeof(string))
                {
                    var nameLow = f.Name.ToLowerInvariant();
                    if (nameLow.Contains("sound"))
                    {
                        _cueDefSoundsField = f;
                        break;
                    }
                }
            }

            var mgAsm = typeof(Cue).Assembly;
            var xsType = mgAsm.GetType("Microsoft.Xna.Framework.Audio.XactSoundBankSound");
            var clipType = mgAsm.GetType("Microsoft.Xna.Framework.Audio.XactClip");
            _playWaveEventType = mgAsm.GetType("Microsoft.Xna.Framework.Audio.PlayWaveEvent");
            var pwvType = mgAsm.GetType("Microsoft.Xna.Framework.Audio.PlayWaveVariant");

            if (xsType != null)
            {
                _xsComplexField = xsType.GetField("complexSound", anyInst);
                _xsSoundClipsField = xsType.GetField("soundClips", anyInst);
                _xsSoundBankField = xsType.GetField("soundBank", anyInst);
                _xsWaveBankIndexField = xsType.GetField("waveBankIndex", anyInst);
                _xsTrackIndexField = xsType.GetField("trackIndex", anyInst);
            }
            if (clipType != null)
            {
                _clipEventsField = clipType.GetField("clipEvents", anyInst);
            }
            if (_playWaveEventType != null)
            {
                _pweVariantsField = _playWaveEventType.GetField("_variants", anyInst);
            }
            if (pwvType != null)
            {
                _pwvSoundBankField = pwvType.GetField("soundBank", anyInst);
                _pwvWaveBankField = pwvType.GetField("waveBank", anyInst);
                _pwvTrackField = pwvType.GetField("track", anyInst);
            }

            return _wbSoundsField != null
                && _wbFileNameField != null
                && _wbDecodeFormatMethod != null
                && _seInternalCtor != null
                && _cueWrapperCueField != null
                && _cueXactSoundsField != null
                && _xsComplexField != null;
        }

        private static void EvictBank(WaveBank wb, ref int totalEvicted, ref long totalBytes)
        {
            if (wb == null) return;

            var sounds = _wbSoundsField.GetValue(wb) as SoundEffect[];
            var filePath = _wbFileNameField.GetValue(wb) as string;
            if (sounds == null || string.IsNullOrEmpty(filePath) || !File.Exists(filePath))
                return;

            var state = new LazyBankState
            {
                Bank = wb,
                FilePath = filePath,
                Sounds = sounds
            };

            using (var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read))
            using (var br = new BinaryReader(fs))
            {
                uint sig = br.ReadUInt32();
                if (sig != 0x444E4257) return; // 'WBND'
                int version = br.ReadInt32();
                int headerVersion = br.ReadInt32();

                int[] segOff = new int[5];
                int[] segLen = new int[5];
                for (int s = 0; s < 5; s++)
                {
                    segOff[s] = br.ReadInt32();
                    segLen[s] = br.ReadInt32();
                }

                fs.Seek(segOff[0], SeekOrigin.Begin);
                uint bankFlags = br.ReadUInt32();
                int entryCount = br.ReadInt32();
                br.ReadBytes(64); // bankName
                int metaElemSize = br.ReadInt32();
                int nameElemSize = br.ReadInt32();
                int alignment = br.ReadInt32();
                int compactFormat = br.ReadInt32();

                bool compact = (bankFlags & 0x00020000u) != 0;
                if (compact || metaElemSize < 24)
                    return;

                long waveBase = segOff[4];
                for (int i = 0; i < entryCount && i < sounds.Length; i++)
                {
                    fs.Seek(segOff[1] + (long)i * metaElemSize, SeekOrigin.Begin);
                    uint flagsAndDur = br.ReadUInt32();
                    int fmt = br.ReadInt32();
                    int playOff = br.ReadInt32();
                    int playLen = br.ReadInt32();
                    int loopStart = br.ReadInt32();
                    int loopLen = br.ReadInt32();

                    if (playLen > BgmThresholdBytes)
                    {
                        state.LazyTracks[i] = new TrackMeta
                        {
                            Format = fmt,
                            AbsOffset = waveBase + playOff,
                            Length = playLen,
                            LoopStart = loopStart,
                            LoopLength = loopLen
                        };

                        if (sounds[i] != null)
                        {
                            try { sounds[i].Dispose(); } catch { }
                            sounds[i] = null;
                        }

                        totalEvicted++;
                        totalBytes += playLen;
                    }
                }
            }

            if (state.LazyTracks.Count > 0)
            {
                Banks[wb] = state;
            }
        }

        internal static void EnsureCueLoaded(ICue icue)
        {
            if (icue == null || Banks.Count == 0) return;

            try
            {
                if (icue is LazyCue lc)
                    icue = lc.Inner;

                if (icue is CueWrapper cw)
                {
                    var rawCue = _cueWrapperCueField.GetValue(cw) as Cue;
                    if (rawCue != null)
                    {
                        var xsList = _cueXactSoundsField.GetValue(rawCue) as IEnumerable;
                        EnsureXactSoundsLoaded(xsList);
                    }
                }
            }
            catch (Exception ex)
            {
                _monitor?.Log($"[LazyXWB] EnsureCueLoaded error: {ex.Message}", LogLevel.Trace);
            }
        }

        internal static void EnsureCueByNameLoaded(ISoundBank inner, string name)
        {
            if (inner == null || string.IsNullOrEmpty(name) || Banks.Count == 0) return;

            try
            {
                if (!inner.Exists(name)) return;

                if (_cueDefSoundsField != null)
                {
                    var def = inner.GetCueDefinition(name);
                    if (def != null)
                    {
                        var xsList = _cueDefSoundsField.GetValue(def) as IEnumerable;
                        if (xsList != null)
                        {
                            EnsureXactSoundsLoaded(xsList);
                            return;
                        }
                    }
                }

                // Fallback: inspect Cue instance directly
                var tempCue = inner.GetCue(name);
                if (tempCue != null)
                {
                    EnsureCueLoaded(tempCue);
                    try { tempCue.Dispose(); } catch { }
                }
            }
            catch (Exception ex)
            {
                _monitor?.Log($"[LazyXWB] EnsureCueByNameLoaded({name}) error: {ex.Message}", LogLevel.Trace);
            }
        }

        private static void EnsureXactSoundsLoaded(IEnumerable xsList)
        {
            if (xsList == null) return;

            foreach (var xs in xsList)
            {
                if (xs == null) continue;
                bool complex = (bool)_xsComplexField.GetValue(xs);
                if (!complex)
                {
                    var sb = _xsSoundBankField.GetValue(xs) as SoundBank;
                    int wbIdx = (int)_xsWaveBankIndexField.GetValue(xs);
                    int trackIdx = (int)_xsTrackIndexField.GetValue(xs);
                    EnsureTrackLoaded(sb, wbIdx, trackIdx);
                }
                else
                {
                    var clips = _xsSoundClipsField.GetValue(xs) as Array;
                    if (clips == null) continue;
                    foreach (var clip in clips)
                    {
                        if (clip == null) continue;
                        var events = _clipEventsField?.GetValue(clip) as Array;
                        if (events == null) continue;
                        foreach (var ev in events)
                        {
                            if (ev == null || ev.GetType() != _playWaveEventType) continue;
                            var variants = _pweVariantsField?.GetValue(ev) as IEnumerable;
                            if (variants == null) continue;
                            foreach (var v in variants)
                            {
                                if (v == null) continue;
                                var sb = _pwvSoundBankField.GetValue(v) as SoundBank;
                                int wbIdx = (int)_pwvWaveBankField.GetValue(v);
                                int trackIdx = (int)_pwvTrackField.GetValue(v);
                                EnsureTrackLoaded(sb, wbIdx, trackIdx);
                            }
                        }
                    }
                }
            }
        }

        private static WaveBank ResolveWaveBank(SoundBank sb, int wbIdx)
        {
            if (sb == null || wbIdx < 0) return null;

            var wbs = _sbWaveBanksField?.GetValue(sb) as WaveBank[];
            if (wbs != null && wbIdx < wbs.Length && wbs[wbIdx] != null)
                return wbs[wbIdx];

            var names = _sbWaveBankNamesField?.GetValue(sb) as string[];
            var engine = _sbAudioEngineField?.GetValue(sb) as AudioEngine;
            var dict = engine != null ? _engineWavebanksField?.GetValue(engine) as Dictionary<string, WaveBank> : null;

            if (names != null && wbIdx < names.Length && dict != null && dict.TryGetValue(names[wbIdx], out var wb) && wb != null)
            {
                if (wbs != null && wbIdx < wbs.Length)
                    wbs[wbIdx] = wb;
                return wb;
            }

            return null;
        }

        private static void EnsureTrackLoaded(SoundBank sb, int wbIdx, int trackIdx)
        {
            if (trackIdx < 0) return;

            var wb = ResolveWaveBank(sb, wbIdx);
            if (wb == null || !Banks.TryGetValue(wb, out var state))
                return;

            if (!state.LazyTracks.TryGetValue(trackIdx, out var meta))
                return;

            lock (SyncLock)
            {
                if (state.Sounds[trackIdx] != null)
                {
                    TouchLru(state, trackIdx);
                    return;
                }

                byte[] data = new byte[meta.Length];
                using (var fs = new FileStream(state.FilePath, FileMode.Open, FileAccess.Read, FileShare.Read))
                {
                    fs.Seek(meta.AbsOffset, SeekOrigin.Begin);
                    int readTotal = 0;
                    while (readTotal < meta.Length)
                    {
                        int n = fs.Read(data, readTotal, meta.Length - readTotal);
                        if (n <= 0) break;
                        readTotal += n;
                    }
                }

                object[] decArgs = new object[] { meta.Format, null, 0, 0, 0, 0 };
                object decTarget = _wbDecodeFormatMethod.IsStatic ? null : (object)state.Bank;
                _wbDecodeFormatMethod.Invoke(decTarget, decArgs);

                var se = (SoundEffect)_seInternalCtor.Invoke(new object[]
                {
                    decArgs[1],
                    data,
                    decArgs[2],
                    decArgs[3],
                    decArgs[4],
                    meta.LoopStart,
                    meta.LoopLength
                });

                state.Sounds[trackIdx] = se;
                Lru.AddLast((state, trackIdx));

                while (Lru.Count > MaxLoadedBgm)
                {
                    var oldest = Lru.First.Value;
                    Lru.RemoveFirst();
                    var oldSe = oldest.Bank.Sounds[oldest.TrackIndex];
                    oldest.Bank.Sounds[oldest.TrackIndex] = null;
                    if (oldSe != null)
                    {
                        try { oldSe.Dispose(); } catch { }
                    }
                }

                _reloadLogCount++;
                var lvl = _reloadLogCount <= 6 ? LogLevel.Info : LogLevel.Trace;
                _monitor?.Log($"[LazyXWB] Loaded track #{trackIdx} ({meta.Length / 1024} KB) | LRU={Lru.Count}/{MaxLoadedBgm}", lvl);
            }
        }

        private static void TouchLru(LazyBankState state, int trackIdx)
        {
            for (var node = Lru.First; node != null; node = node.Next)
            {
                if (ReferenceEquals(node.Value.Bank, state) && node.Value.TrackIndex == trackIdx)
                {
                    Lru.Remove(node);
                    Lru.AddLast(node);
                    return;
                }
            }
            Lru.AddLast((state, trackIdx));
        }

        private sealed class LazySoundBank : ISoundBank
        {
            private readonly ISoundBank _inner;

            public LazySoundBank(ISoundBank inner)
            {
                _inner = inner;
            }

            public bool IsInUse => _inner.IsInUse;
            public bool IsDisposed => _inner.IsDisposed;

            public ICue GetCue(string name)
            {
                var cue = _inner.GetCue(name);
                if (cue == null) return null;
                EnsureCueLoaded(cue);
                return cue is LazyCue ? cue : new LazyCue(cue);
            }

            public void PlayCue(string name)
            {
                EnsureCueByNameLoaded(_inner, name);
                _inner.PlayCue(name);
            }

            public void PlayCue(string name, AudioListener listener, AudioEmitter emitter)
            {
                EnsureCueByNameLoaded(_inner, name);
                _inner.PlayCue(name, listener, emitter);
            }

            public void AddCue(CueDefinition definition) => _inner.AddCue(definition);
            public bool Exists(string name) => _inner.Exists(name);
            public CueDefinition GetCueDefinition(string name) => _inner.GetCueDefinition(name);
            public void Dispose() => _inner.Dispose();
        }

        private sealed class LazyCue : ICue
        {
            internal readonly ICue Inner;

            public LazyCue(ICue inner)
            {
                Inner = inner;
            }

            public bool IsStopped => Inner.IsStopped;
            public bool IsStopping => Inner.IsStopping;
            public bool IsPlaying => Inner.IsPlaying;
            public bool IsPaused => Inner.IsPaused;
            public string Name => Inner.Name;
            public float Pitch { get => Inner.Pitch; set => Inner.Pitch = value; }
            public float Volume { get => Inner.Volume; set => Inner.Volume = value; }
            public bool IsPitchBeingControlledByRPC => Inner.IsPitchBeingControlledByRPC;

            public void Play()
            {
                EnsureCueLoaded(Inner);
                Inner.Play();
            }

            public void Pause() => Inner.Pause();

            public void Resume()
            {
                EnsureCueLoaded(Inner);
                Inner.Resume();
            }

            public void Stop(AudioStopOptions options) => Inner.Stop(options);
            public void SetVariable(string var, int val) => Inner.SetVariable(var, val);
            public void SetVariable(string var, float val) => Inner.SetVariable(var, val);
            public float GetVariable(string var) => Inner.GetVariable(var);
            public void Dispose() => Inner.Dispose();
        }
    }
}