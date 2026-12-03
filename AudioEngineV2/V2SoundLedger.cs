using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Text;
using RealisticSoundPlus.Patches;
using Sandbox.Game.Entities;
using Sandbox.Game.Entities.Character;
using Sandbox.Game.World;
using Sandbox.ModAPI;
using VRage.Audio;
using VRage.Game.Entity;
using VRage.Input;
using VRage.Utils;
using VRageMath;

namespace RealisticSoundPlus.AudioEngineV2
{
    // The sound ledger: a structured, per-session record of EVERY voice the game is playing - whether or not the mod
    // touches it - with the mod's decision for it, the muffle components behind that decision, what is actually on
    // the native voice, and the environment the player was in at that moment. Written as JSON Lines via V2SessionLog.
    //
    // Row types ("t"):
    //   session   file header                     legend    key glossary
    //   settings  every plugin setting            env       player environment: game's view vs the mod's view
    //   vs        voice started (play hook)       v         voice state (written on change + every keyframe)
    //   ve        voice ended                     mark      user bug marker (see captures folder)
    //   dump      legacy text summaries at a mark
    //
    // It only observes: nothing here changes a voice. Runs at 4 Hz on the game thread, only while debug logging is on
    // and a world is loaded.
    internal static class V2SoundLedger
    {
        private const double TickSeconds = 0.25;
        private const double KeyframeSeconds = 5.0;
        private const double CoverageSeconds = 30.0;
        private const double DecisionFreshSeconds = 1.5;
        private const double UnseenGraceSeconds = 0.6;
        private const int MaxQueuedStarts = 8192;

        private struct StartEvent
        {
            public IMySourceVoice Voice;
            public MyCueId Cue;
            public MyEntity3DSoundEmitter Emitter;
            public string Dim;
            public string Via;
            public double Ts;
        }

        private sealed class Track
        {
            public int Id;
            public string Cue;
            public string Kind = "?";
            public string Via;
            public string Dim;
            public double StartTs;
            public double LastSeenTs;
            public int Tick;
            public int Sig;
            public bool SeenPlaying;
            public bool EmitterResolved;
            public MyEntity3DSoundEmitter Emitter;
            public long EntityId;
            public string EntityType;
            public string Block;
            public string BlockName;
            public long GridId;
            public bool IsV2Emitter;
            public bool IsEngineEmitter;
            public string DecisionCategory;
            public string DecisionReason;
            public string DecisionDetail;
            public string DecisionKey;
            public float LastMuffle;
            public float LastTargetHz;
            public bool LastControlled;
            public CueStats Stats;
        }

        private sealed class CueStats
        {
            public string Cue;
            public string Kinds = string.Empty;
            public int Plays;
            public int NullPlays;
            public int Ended;
            public int UnseenOneShots;
            public double DurationSum;
            public int Ticks;
            public int ControlledTicks;
            public int MuffledTicks;
            public float MuffleMin = float.MaxValue;
            public float MuffleMax;
            public double MuffleSum;
            public float MaxOutput;
            public double FirstTs;
            public double LastTs;
            public readonly Dictionary<string, int> Decisions = new Dictionary<string, int>(StringComparer.Ordinal);
        }

        private static readonly ConcurrentQueue<StartEvent> Starts = new ConcurrentQueue<StartEvent>();
        private static readonly Dictionary<IMySourceVoice, Track> Tracks = new Dictionary<IMySourceVoice, Track>();
        private static readonly Dictionary<string, CueStats> Stats = new Dictionary<string, CueStats>(StringComparer.Ordinal);
        private static readonly List<KeyValuePair<IMySourceVoice, Track>> EndScratch = new List<KeyValuePair<IMySourceVoice, Track>>();
        private static readonly V2Json Json = new V2Json();
        private static MethodInfo _selectEffectMethod;
        private static bool _selectEffectResolved;
        private static int _nextId = 1;
        private static int _tick;
        private static int _generation = -1;
        private static int _queuedStarts;
        private static long _droppedStarts;
        private static double _lastTickTs = -1.0;
        private static double _lastKeyTs = -1.0;
        private static double _lastCoverageTs;
        private static bool _forceKeyframe;
        private static bool _headerPending;
        private static bool _wasActive;
        private static bool _disabled;
        private static int _failures;
        private static int _envSig;
        private static double _lastTickCostMs;
        private static double _maxTickCostMs;

        // per-tick counters (reported in the env row)
        private static int _nSound, _nHud, _nMusic, _nBlock, _nEnv, _nLocal, _nEngine, _nUi, _nNone, _nControlled, _nMuffled;

        public static bool Active => !_disabled && V2SessionLog.Enabled;

        // Called from the play hooks (any thread - sound updates can run in parallel). Does the minimum: queue it.
        public static void OnVoiceStarted(object voice, MyCueId cue, object emitter, string dim, string via)
        {
            if (!Active)
                return;

            if (_queuedStarts >= MaxQueuedStarts)
            {
                System.Threading.Interlocked.Increment(ref _droppedStarts);
                return;
            }

            System.Threading.Interlocked.Increment(ref _queuedStarts);
            Starts.Enqueue(new StartEvent
            {
                Voice = voice as IMySourceVoice,
                Cue = cue,
                Emitter = emitter as MyEntity3DSoundEmitter,
                Dim = dim,
                Via = via,
                Ts = V2SessionLog.Now
            });
        }

        // Called before V2SessionLog rolls to a new session file: finish the coverage report for the ending session.
        public static void OnSessionReset(string reason)
        {
            try
            {
                if (Stats.Count > 0 && V2SessionLog.Stamp != null)
                    WriteCoverage(V2SessionLog.Now);
            }
            catch
            {
            }

            ClearState();
        }

        public static void Update()
        {
            if (!Active || MyAudio.Static == null || MyAPIGateway.Session == null)
            {
                if (_wasActive)
                {
                    _wasActive = false;
                    DrainAndDiscardStarts();
                }
                return;
            }

            _wasActive = true;
            try
            {
                PollHotkey();
                double now = V2SessionLog.Now;
                if (!_forceKeyframe && _lastTickTs >= 0.0 && now - _lastTickTs < TickSeconds && now >= _lastTickTs)
                    return;

                _lastTickTs = now;
                Tick(now);
            }
            catch (Exception ex)
            {
                if (++_failures >= 3)
                {
                    _disabled = true;
                    MyLog.Default.WriteLineAndConsole("[RealisticSoundPlus] Sound ledger disabled after repeated errors: " + ex);
                }
            }
        }

        // Drops a bug marker: stamps the log, saves the previous ~45 s (plus the next 15 s) to its own capture file,
        // and forces a full snapshot of every voice + the environment + all settings into it.
        public static string RequestMark(string note)
        {
            if (!Active)
                return "Debug logging is off - turn it on (RSP menu, bottom row) before marking.";
            if (MyAPIGateway.Session == null)
                return "No world loaded.";

            note = string.IsNullOrWhiteSpace(note) ? null : note.Trim();
            string path = V2SessionLog.BeginCapture(note, out int number);
            if (path == null)
                return "Could not start a capture (session log unavailable).";

            double now = V2SessionLog.Now;
            Json.Begin("mark", now)
                .I("n", number)
                .S("note", note ?? string.Empty)
                .S("local", DateTime.Now.ToString("HH:mm:ss", CultureInfo.InvariantCulture))
                .S("utc", DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture));
            V2SessionLog.Write(Json.End());
            WriteDumpRow(now);
            _headerPending = true;
            _forceKeyframe = true;

            string message = "Mark " + number.ToString(CultureInfo.InvariantCulture) + " saved" + (note != null ? " (" + note + ")" : string.Empty) + ".";
            try
            {
                MyAPIGateway.Utilities?.ShowNotification("RSP " + message, 3000);
            }
            catch
            {
            }

            return message;
        }

        private static void PollHotkey()
        {
            IMyInput input = MyInput.Static;
            if (input == null)
                return;

            if (input.IsNewKeyPressed(MyKeys.M) && input.IsAnyCtrlKeyPressed() && input.IsAnyShiftKeyPressed())
                RequestMark(null);
        }

        private static void Tick(double now)
        {
            long startTicks = Stopwatch.GetTimestamp();
            _tick++;
            if (V2SessionLog.Generation != _generation)
            {
                _generation = V2SessionLog.Generation;
                ClearState();
                _headerPending = true;
                _forceKeyframe = true;
                _lastCoverageTs = now;
            }

            bool keyframe = _forceKeyframe || _lastKeyTs < 0.0 || now - _lastKeyTs >= KeyframeSeconds;
            _forceKeyframe = false;
            if (keyframe)
                _lastKeyTs = now;

            RealisticSoundPlusSettings settings = SettingsManager.Current;
            if (_headerPending)
            {
                _headerPending = false;
                WriteLegendRow(now);
                WriteSettingsRow(now, settings);
            }

            Vector3D listener = AudioEngineV2Runtime.Listener.Position;
            if (listener == Vector3D.Zero)
                listener = MyAPIGateway.Session?.Camera?.Position ?? Vector3D.Zero;

            _nSound = _nHud = _nMusic = _nBlock = _nEnv = _nLocal = _nEngine = _nUi = _nNone = _nControlled = _nMuffled = 0;
            DrainStarts(now, listener);

            MyPlayedSounds played = MyAudio.Static.GetCurrentlyPlayedSounds();
            ProcessList("S", played.Sound, now, keyframe, listener, settings);
            ProcessList("H", played.Hud, now, keyframe, listener, settings);
            ProcessList("M", played.Music, now, keyframe, listener, settings);
            EndMissing(now);
            V2PlayerFilterRuntime.PurgeDecisions(now - 3.0);

            _lastTickCostMs = (Stopwatch.GetTimestamp() - startTicks) * 1000.0 / Stopwatch.Frequency;
            if (_lastTickCostMs > _maxTickCostMs)
                _maxTickCostMs = _lastTickCostMs;

            WriteEnvRow(now, keyframe, listener, settings);
            if (keyframe)
                _maxTickCostMs = 0.0;

            if (now - _lastCoverageTs >= CoverageSeconds)
            {
                _lastCoverageTs = now;
                WriteCoverage(now);
            }
        }

        private static void ClearState()
        {
            Tracks.Clear();
            Stats.Clear();
            DrainAndDiscardStarts();
            _nextId = 1;
            _lastKeyTs = -1.0;
            _lastTickTs = -1.0;
            _envSig = 0;
        }

        private static void DrainAndDiscardStarts()
        {
            while (Starts.TryDequeue(out _))
            {
            }

            System.Threading.Interlocked.Exchange(ref _queuedStarts, 0);
        }

        // ---- voice lifecycle --------------------------------------------------------------------------------------

        private static void DrainStarts(double now, Vector3D listener)
        {
            while (Starts.TryDequeue(out StartEvent ev))
            {
                System.Threading.Interlocked.Decrement(ref _queuedStarts);
                IMySourceVoice voice = ev.Voice;
                string cue = voice != null && voice.IsValid ? voice.CueEnum.ToString() : ev.Cue.ToString();
                if (string.IsNullOrEmpty(cue))
                    cue = "?";

                if (voice == null)
                {
                    // The engine declined to play it (no free voice, cue missing, too far...). Counted, not rowed.
                    GetStats(cue, now).NullPlays++;
                    continue;
                }

                if (Tracks.TryGetValue(voice, out Track existing))
                {
                    // PlaySound calls GetSound internally, so both hooks report the same start: keep the first.
                    if (string.Equals(existing.Cue, cue, StringComparison.Ordinal) && ev.Ts - existing.StartTs < 1.0)
                    {
                        if (existing.Emitter == null && ev.Emitter != null)
                        {
                            existing.Emitter = ev.Emitter;
                            existing.EmitterResolved = false;
                        }
                        continue;
                    }

                    EndTrack(voice, existing, ev.Ts, "voice-reused");
                }

                Track track = StartTrack(voice, cue, ev.Emitter, ev.Dim, ev.Ts, ev.Via);
                ResolveEmitterInfo(track, voice);
                Json.Begin("vs", ev.Ts).I("id", track.Id).S("cue", cue).S("via", ev.Via);
                AppendSource(track, listener, false);
                Write(Json.End());
            }
        }

        private static Track StartTrack(IMySourceVoice voice, string cue, MyEntity3DSoundEmitter emitter, string dim, double ts, string via)
        {
            Track track = new Track
            {
                Id = _nextId++,
                Cue = cue,
                Via = via,
                Dim = dim,
                StartTs = ts,
                LastSeenTs = ts,
                Emitter = emitter,
                Stats = GetStats(cue, ts)
            };
            track.Stats.Plays++;
            Tracks[voice] = track;
            return track;
        }

        private static void EndMissing(double now)
        {
            EndScratch.Clear();
            foreach (KeyValuePair<IMySourceVoice, Track> pair in Tracks)
            {
                Track track = pair.Value;
                if (track.Tick == _tick)
                    continue;

                // A hooked voice may not have reached "playing" by the first tick after it was requested.
                if (!track.SeenPlaying && now - track.StartTs < UnseenGraceSeconds)
                    continue;

                EndScratch.Add(pair);
            }

            for (int i = 0; i < EndScratch.Count; i++)
                EndTrack(EndScratch[i].Key, EndScratch[i].Value, now, EndScratch[i].Value.SeenPlaying ? "stopped" : "never-seen-playing");
            EndScratch.Clear();
        }

        private static void EndTrack(IMySourceVoice voice, Track track, double now, string why)
        {
            Tracks.Remove(voice);
            double duration = Math.Max(0.0, (track.SeenPlaying ? track.LastSeenTs : now) - track.StartTs);
            CueStats stats = track.Stats;
            stats.Ended++;
            stats.DurationSum += duration;

            // A one-shot shorter than a ledger tick was never rowed - but the 50 ms filter pass may still have judged
            // it. Pull that verdict so short sounds (door clunks, impacts, tool hits) are not invisible.
            if (!track.SeenPlaying)
            {
                stats.UnseenOneShots++;
                if (V2PlayerFilterRuntime.TryGetDecision(voice, out V2PlayerFilterRuntime.VoiceDecision decision)
                    && decision.Ts >= track.StartTs - 0.05
                    && now - decision.Ts <= 3.0)
                {
                    AdoptDecision(track, ref decision);
                    AccumulateDecision(track, stats, 0f);
                }
                else
                {
                    track.DecisionCategory = "none";
                    track.DecisionReason = "too-short-to-evaluate";
                    track.DecisionDetail = null;
                    track.DecisionKey = "none/too-short-to-evaluate";
                    Bump(stats.Decisions, track.DecisionKey);
                }
            }

            Json.Begin("ve", now)
                .I("id", track.Id)
                .S("cue", track.Cue)
                .S("k", track.Kind)
                .N("dur", duration, 2)
                .B("seen", track.SeenPlaying)
                .S("end", why)
                .S("cat", track.DecisionCategory)
                .S("why", track.DecisionReason)
                .S("detail", track.DecisionDetail);
            if (track.LastControlled)
                Json.N("muff", track.LastMuffle, 2).N("hz", track.LastTargetHz, 0);
            Write(Json.End());
        }

        // ---- per-tick voice rows ----------------------------------------------------------------------------------

        private static void ProcessList(string kind, List<IMySourceVoice> voices, double now, bool keyframe, Vector3D listener, RealisticSoundPlusSettings settings)
        {
            if (voices == null)
                return;

            for (int i = 0; i < voices.Count; i++)
            {
                IMySourceVoice voice = voices[i];
                if (voice == null || !voice.IsValid || !voice.IsPlaying)
                    continue;
                if (V2ReverbDiagnosticPing.IsOwnedWetVoice(voice))
                    continue;

                ProcessVoice(kind, voice, now, keyframe, listener, settings);
            }
        }

        private static void ProcessVoice(string kind, IMySourceVoice voice, double now, bool keyframe, Vector3D listener, RealisticSoundPlusSettings settings)
        {
            string cue = voice.CueEnum.ToString();
            if (string.IsNullOrEmpty(cue))
                cue = "?";

            if (!Tracks.TryGetValue(voice, out Track track) || !string.Equals(track.Cue, cue, StringComparison.Ordinal))
            {
                if (track != null)
                    EndTrack(voice, track, now, "voice-reused");
                track = StartTrack(voice, cue, null, null, now, "poll");
            }

            bool first = !track.SeenPlaying;
            track.SeenPlaying = true;
            track.Kind = kind;
            track.Tick = _tick;
            track.LastSeenTs = now;
            ResolveEmitterInfo(track, voice);

            float volume = voice.Volume;
            float multiplier = voice.VolumeMultiplier;
            float output = volume * multiplier;

            // The mod's decision for this voice (from the 50 ms filter pass).
            bool hasDecision = V2PlayerFilterRuntime.TryGetDecision(voice, out V2PlayerFilterRuntime.VoiceDecision decision)
                && now - decision.Ts <= DecisionFreshSeconds
                && (track.Via == "poll" || decision.Ts >= track.StartTs - 0.05);
            if (hasDecision)
            {
                AdoptDecision(track, ref decision);
            }
            else
            {
                string reason = !settings.PlayerFilterEnabled
                    ? "player-filter-off"
                    : (kind == "M" ? "music-bus-not-processed" : (kind == "H" ? "hud-bus-not-processed" : "not-evaluated"));
                if (!ReferenceEquals(track.DecisionReason, reason))
                {
                    track.DecisionCategory = track.IsV2Emitter || track.IsEngineEmitter ? "engine" : "none";
                    track.DecisionReason = reason;
                    track.DecisionDetail = null;
                    track.DecisionKey = null;
                }

                track.LastControlled = false;
            }

            // The last filter the mod wrote to this voice during THIS playback (a pooled voice keeps the record of
            // its previous sound, hence the age test). Not a native read-back - that call can hang the game, see
            // RspDynamicAudioFilters.TryGetLastWrittenFilter.
            string actualType = null;
            float actualHz = 0f, actualOneOverQ = 0f, actualRate = 0f;
            bool hasActual = RspDynamicAudioFilters.TryGetLastWrittenFilter(voice, out actualType, out actualHz, out actualOneOverQ, out actualRate, out double wroteAgo)
                && wroteAgo <= now - track.StartTs + 0.05;

            Vector3D source = Vector3D.Zero;
            float distance = -1f;
            if (track.Emitter != null)
            {
                try
                {
                    // MyEntity3DSoundEmitter.SourcePosition is CAMERA-RELATIVE (entity centre - camera), not a world
                    // position: its length IS the distance. (Subtracting the listener's world position from it gave
                    // millions of metres that changed every tick and re-rowed every voice four times a second.)
                    source = track.Emitter.SourcePosition;
                    if (source != Vector3D.Zero)
                        distance = (float)source.Length();
                }
                catch
                {
                }
            }

            // counters + coverage
            switch (kind)
            {
                case "S": _nSound++; break;
                case "H": _nHud++; break;
                default: _nMusic++; break;
            }

            switch (track.DecisionCategory)
            {
                case "block": _nBlock++; break;
                case "env": _nEnv++; break;
                case "local": _nLocal++; break;
                case "engine": _nEngine++; break;
                case "ui": _nUi++; break;
                default: _nNone++; break;
            }

            if (track.LastControlled)
            {
                _nControlled++;
                if (track.LastMuffle > 0.10f)
                    _nMuffled++;
            }

            CueStats stats = track.Stats;
            stats.Ticks++;
            stats.LastTs = now;
            if (stats.Kinds.IndexOf(kind, StringComparison.Ordinal) < 0)
                stats.Kinds += kind;
            if (output > stats.MaxOutput)
                stats.MaxOutput = output;
            AccumulateDecision(track, stats, output);

            // Change signature: write a row only when something meaningful moved (or on a keyframe / first sight).
            int sig = 17;
            unchecked
            {
                sig = sig * 31 + (track.DecisionCategory != null ? track.DecisionCategory.GetHashCode() : 0);
                sig = sig * 31 + (track.DecisionReason != null ? track.DecisionReason.GetHashCode() : 0);
                sig = sig * 31 + (track.DecisionDetail != null ? track.DecisionDetail.GetHashCode() : 0);
                sig = sig * 31 + Quantize(output, 25f);
                sig = sig * 31 + Quantize(multiplier, 25f);
                sig = sig * 31 + (distance < 0f ? -1 : (int)(distance / 3f));
                if (hasDecision && decision.HasSample)
                {
                    sig = sig * 31 + Quantize(decision.Sample.Muffle, 25f);
                    sig = sig * 31 + QuantizeLog(decision.Sample.Frequency);
                    sig = sig * 31 + Quantize(decision.Sample.VolumeGain, 25f);
                    sig = sig * 31 + (decision.Sample.Applied ? 1 : 0);
                    if (decision.HasAux)
                    {
                        sig = sig * 31 + (decision.Aux.MainRayBlocked ? 1 : 0);
                        sig = sig * 31 + (decision.Aux.AirPathAvailable ? 2 : 0);
                        sig = sig * 31 + (decision.Aux.MergedFromAirPath ? 4 : 0);
                        sig = sig * 31 + (decision.Aux.RepositionApplied ? 8 : 0);
                        sig = sig * 31 + (decision.Aux.SealedExtraApplied ? 16 : 0);
                        sig = sig * 31 + (decision.Aux.SameOxygenRoom ? 32 : 0);
                    }
                }

                if (hasActual)
                {
                    sig = sig * 31 + QuantizeLog(actualHz);
                    sig = sig * 31 + (actualType != null ? actualType.GetHashCode() : 0);
                }
            }

            if (!keyframe && !first && sig == track.Sig)
                return;

            track.Sig = sig;
            Json.Begin("v", now)
                .I("id", track.Id)
                .S("cue", cue)
                .S("k", kind);
            if (first)
                Json.B("new", true).S("via", track.Via);
            Json.B("loop", voice.IsLoopable)
                .N("vol", volume, 3)
                .N("mul", multiplier, 3)
                .N("out", output, 3);

            AppendSource(track, listener, true);

            Json.S("cat", track.DecisionCategory)
                .S("why", track.DecisionReason)
                .S("detail", track.DecisionDetail);

            if (hasDecision && decision.HasSample)
            {
                V2PlayerFilterSample s = decision.Sample;
                Json.Obj("mod")
                    .N("muff", s.Muffle, 3)
                    .N("hz", s.Frequency, 0)
                    .N("q", s.Q, 2)
                    .N("atm", s.LocalAtmosphere, 3)
                    .N("gain", s.VolumeGain, 3)
                    .N("baseMul", s.BaseVoiceMultiplier, 3)
                    .N("tgtMul", s.TargetMultiplier, 3)
                    .B("applied", s.Applied)
                    .I("wroteHz", decision.WroteHz);
                if (s.HullGain > 0.0005f)
                    Json.N("airGain", s.AirGain, 3).N("hullGain", s.HullGain, 3).N("hullAir", s.HullAirGain, 3).N("contact", s.ContactGain, 3).N("hullCpl", s.HullCoupling, 2);
                if (s.EnvironmentCarrierForced)
                    Json.B("carrierForced", true);
                if (s.EnvironmentCarrierUnavailable)
                    Json.B("carrierUnavailable", true);
                Json.Close();

                if (decision.HasAux)
                {
                    V2AuxSourceOcclusionSample a = decision.Aux;
                    Json.Obj("occ")
                        .N("final", a.FinalMuffling, 3)
                        .N("cont", a.ContinuousMuffling, 3)
                        .N("path", a.PathMuffling, 3)
                        .N("occl", a.Occlusion, 3)
                        .N("preAir", a.PreAirPathMuffling, 3)
                        .N("blockedM", a.EstimatedBlockedLength, 2)
                        .B("rayBlocked", a.MainRayBlocked)
                        .N("open", a.OpenFraction, 2)
                        .B("air", a.AirPathAvailable)
                        .N("airLen", a.AirPathLength, 1)
                        .B("airMerged", a.MergedFromAirPath)
                        .B("sealedExtra", a.SealedExtraApplied)
                        .B("roomCmp", a.RoomComparisonAvailable)
                        .B("sameRoom", a.SameOxygenRoom)
                        .S("room", a.RoomComparison)
                        .N("atm", a.LocalAtmosphere, 3)
                        .N("pathLen", a.PathLength, 1)
                        .N("vanRange", a.VanillaMaxDistance, 0)
                        .N("effRange", a.EffectiveRange, 0)
                        .B("customRange", a.CustomRangeApplied)
                        .N("distGainVan", a.VanillaDistanceGain, 3)
                        .N("distGainWant", a.DesiredDistanceGain, 3)
                        .N("estGain", a.EstimatedGain, 3)
                        .N("estHz", a.EstimatedCutoff, 0)
                        .B("repo", a.RepositionApplied)
                        .N("repoBlend", a.RepositionBlend, 2)
                        .Close();
                }
            }

            if (hasActual)
            {
                Json.Obj("wrote")
                    .S("type", actualType)
                    .N("hz", actualHz, 0)
                    .N("ooq", actualOneOverQ, 2)
                    .N("rate", actualRate, 0)
                    .Close();
            }

            if (V2GlobalReverbRuntime.TryGetBlockSourceDryWet(voice, out float dry, out float wet))
                Json.Obj("rvb").N("dry", dry, 3).N("wet", wet, 3).Close();

            if (track.Emitter != null && V2BlockEmitterReposition.TryGetPlacement(track.Emitter, out Vector3D placed, out Vector3D realSource))
                Json.Obj("moved").N("by", Vector3D.Distance(placed, realSource), 1).V("to", placed).Close();

            Write(Json.End());
        }

        private static void AdoptDecision(Track track, ref V2PlayerFilterRuntime.VoiceDecision decision)
        {
            if (!ReferenceEquals(track.DecisionCategory, decision.Category)
                || !ReferenceEquals(track.DecisionReason, decision.Reason)
                || !ReferenceEquals(track.DecisionDetail, decision.Detail))
            {
                track.DecisionCategory = decision.Category;
                track.DecisionReason = decision.Reason;
                track.DecisionDetail = decision.Detail;
                track.DecisionKey = null;
            }

            track.LastControlled = decision.HasSample;
            if (decision.HasSample)
            {
                track.LastMuffle = decision.Sample.Muffle;
                track.LastTargetHz = decision.Sample.Frequency;
            }
        }

        private static void AccumulateDecision(Track track, CueStats stats, float output)
        {
            if (track.DecisionKey == null)
            {
                track.DecisionKey = (track.DecisionCategory ?? "none") + "/" + (track.DecisionReason ?? "?")
                    + (track.DecisionDetail != null ? ":" + track.DecisionDetail : string.Empty);
            }

            Bump(stats.Decisions, track.DecisionKey);
            if (!track.LastControlled)
                return;

            stats.ControlledTicks++;
            float muffle = track.LastMuffle;
            if (muffle > 0.10f)
                stats.MuffledTicks++;
            if (muffle < stats.MuffleMin)
                stats.MuffleMin = muffle;
            if (muffle > stats.MuffleMax)
                stats.MuffleMax = muffle;
            stats.MuffleSum += muffle;
        }

        private static void ResolveEmitterInfo(Track track, IMySourceVoice voice)
        {
            if (track.EmitterResolved)
                return;

            track.EmitterResolved = true;
            try
            {
                if (track.Emitter == null)
                    RspDynamicAudioFilters.TryResolveEmitter(voice, out track.Emitter);

                MyEntity3DSoundEmitter emitter = track.Emitter;
                if (emitter == null)
                    return;

                MyEntity entity = emitter.Entity;
                if (entity != null)
                {
                    track.EntityId = entity.EntityId;
                    track.EntityType = entity.GetType().Name;
                    if (entity is MyCubeBlock block)
                    {
                        track.Block = block.BlockDefinition != null ? block.BlockDefinition.Id.SubtypeName : null;
                        if (string.IsNullOrEmpty(track.Block) && block.BlockDefinition != null)
                            track.Block = block.BlockDefinition.Id.TypeId.ToString();
                        track.BlockName = block.DisplayNameText;
                        track.GridId = block.CubeGrid != null ? block.CubeGrid.EntityId : 0L;
                    }
                    else if (entity is MyCubeGrid grid)
                    {
                        track.GridId = grid.EntityId;
                    }
                }

                track.IsV2Emitter = AudioEngineV2Runtime.IsV2Emitter(emitter);
                track.IsEngineEmitter = ThrusterFilterPatch.IsEngineAudioEmitter(emitter);
            }
            catch
            {
            }
        }

        // "src": who is making the sound and where, plus the game's own per-emitter verdict (realistic variant chosen,
        // vanilla helmet/cockpit effect it would apply).
        private static void AppendSource(Track track, Vector3D listener, bool includeGameVerdict)
        {
            MyEntity3DSoundEmitter emitter = track.Emitter;
            if (emitter == null)
            {
                Json.S("dim", track.Dim ?? "2d");
                return;
            }

            // Read everything that can throw BEFORE opening the object, so a failure can't leave the row malformed.
            Vector3D source = Vector3D.Zero;
            bool plays2D = false, realistic = false;
            string effect = null;
            float? customMax = null;
            try
            {
                source = emitter.SourcePosition;
                plays2D = emitter.Plays2D;
                if (includeGameVerdict)
                {
                    realistic = ((IMy3DSoundEmitter)emitter).Realistic;
                    effect = ResolveVanillaEffect(emitter);
                    customMax = emitter.CustomMaxDistance;
                }
            }
            catch
            {
            }

            Json.S("dim", plays2D ? "2d" : (track.Dim ?? "3d"));
            Json.Obj("src")
                .I("ent", track.EntityId)
                .S("type", track.EntityType)
                .S("blk", track.Block)
                .S("name", track.BlockName);
            if (track.GridId != 0L)
                Json.I("grid", track.GridId);
            if (source != Vector3D.Zero)
                Json.N("dist", source.Length(), 1).V("rel", source);
            if (track.IsV2Emitter)
                Json.B("rspEmitter", true);
            if (track.IsEngineEmitter)
                Json.B("engineEmitter", true);
            // Engine environment path (what the Engine Env sliders multiply): smoothed muffle, the stretch of the line
            // outside the engines' ship, the solid measured along it, and whether the sealed-room extra applied.
            if (track.IsEngineEmitter && AudioEngineV2Runtime.TryGetEmitterEnvironmentPath(emitter, out V2EngineEnvironmentPathState envPath))
            {
                Json.Obj("envPath")
                    .N("muff", envPath.Muffle, 2)
                    .N("out", envPath.OutsideMeters, 1)
                    .N("solid", envPath.BlockedMeters, 1)
                    .B("sealed", envPath.SealedRoom)
                    .Close();
            }
            if (includeGameVerdict)
            {
                Json.B("realistic", realistic);
                if (effect != null)
                    Json.S("gameFx", effect);
                if (customMax.HasValue)
                    Json.N("customMax", customMax.Value, 0);
            }

            Json.Close();
        }

        // MyEntity3DSoundEmitter.SelectEffect(): the helmet / cockpit / vacuum filter vanilla "realistic sound" would
        // pick for this emitter right now. A pure read (verified by decompile) - it is the GAME'S verdict on the air.
        private static string ResolveVanillaEffect(MyEntity3DSoundEmitter emitter)
        {
            if (!_selectEffectResolved)
            {
                _selectEffectResolved = true;
                try
                {
                    _selectEffectMethod = typeof(MyEntity3DSoundEmitter).GetMethod("SelectEffect", BindingFlags.Instance | BindingFlags.NonPublic);
                }
                catch
                {
                    _selectEffectMethod = null;
                }
            }

            if (_selectEffectMethod == null)
                return null;

            try
            {
                object result = _selectEffectMethod.Invoke(emitter, null);
                string text = result != null ? result.ToString() : null;
                return string.IsNullOrEmpty(text) ? "none" : text;
            }
            catch
            {
                _selectEffectMethod = null;
                return null;
            }
        }

        // ---- environment row --------------------------------------------------------------------------------------

        private static void WriteEnvRow(double now, bool keyframe, Vector3D listenerPosition, RealisticSoundPlusSettings settings)
        {
            V2AudioListenerState listener = AudioEngineV2Runtime.Listener;
            bool hasEnv = V2PlayerEnvironmentTelemetry.TryGetLatest(out V2PlayerEnvironmentSample env);
            ExteriorSoundTransmission.AtmosphereDiagnosis atm = ExteriorSoundTransmission.Diagnose(listenerPosition);
            float effectiveAtmosphere = V2PlayerFilterRuntime.GetEffectiveAtmosphere(hasEnv ? env.LocalAtmosphere : atm.Result, settings);

            // game side
            MyCharacter character = null;
            bool inVoid = false, inAtmosphere = false, inShip = false, hasDetector = false, helmet = false, hasOxygenComp = false;
            bool firstPerson = false, cockpitPressurized = false, inCockpit = false;
            float envOxygen = 0f, charOxygen = 0f, suitOxygen = 0f;
            Vector3D characterPosition = Vector3D.Zero;
            bool realisticSound = false;
            string weather = null;
            float weatherIntensity = 0f;
            try
            {
                MySession session = MySession.Static;
                if (session != null)
                {
                    realisticSound = session.Settings != null && session.Settings.RealisticSound;
                    character = session.LocalCharacter;
                }

                if (character != null)
                {
                    characterPosition = character.PositionComp.GetPosition();
                    firstPerson = character.IsInFirstPersonView;
                    envOxygen = character.EnvironmentOxygenLevel;
                    charOxygen = character.OxygenLevel;
                    if (character.AtmosphereDetectorComp != null)
                    {
                        hasDetector = true;
                        inVoid = character.AtmosphereDetectorComp.InVoid;
                        inAtmosphere = character.AtmosphereDetectorComp.InAtmosphere;
                        inShip = character.AtmosphereDetectorComp.InShipOrStation;
                    }

                    if (character.OxygenComponent != null)
                    {
                        hasOxygenComp = true;
                        helmet = character.OxygenComponent.HelmetEnabled;
                        suitOxygen = character.OxygenComponent.SuitOxygenLevel;
                    }

                    if (character.Parent is MyCockpit cockpit)
                    {
                        inCockpit = true;
                        cockpitPressurized = cockpit.BlockDefinition != null && cockpit.BlockDefinition.IsPressurized;
                    }
                }

                if (MyAPIGateway.Session != null && MyAPIGateway.Session.WeatherEffects != null && listenerPosition != Vector3D.Zero)
                {
                    weather = MyAPIGateway.Session.WeatherEffects.GetWeather(listenerPosition);
                    weatherIntensity = MyAPIGateway.Session.WeatherEffects.GetWeatherIntensity(listenerPosition);
                }
            }
            catch
            {
            }

            string gameStatus = !hasDetector ? "unknown" : (inVoid ? "void" : (inShip ? "ship-or-station" : (inAtmosphere ? "atmosphere" : "not-set")));
            bool vanillaShip = VanillaShipEnvironment.TryGetLatest(out VanillaShipEnvironment.Snapshot ship);

            int sig = 17;
            unchecked
            {
                sig = sig * 31 + (listener.ModeName != null ? listener.ModeName.GetHashCode() : 0);
                sig = sig * 31 + (listener.InsideShip ? 1 : 0) + (listener.SeatedInShip ? 2 : 0) + (listener.VanillaFallback ? 4 : 0) + (firstPerson ? 8 : 0) + (helmet ? 16 : 0);
                sig = sig * 31 + listener.GridEntityId.GetHashCode();
                sig = sig * 31 + gameStatus.GetHashCode();
                sig = sig * 31 + Quantize(envOxygen, 20f) + Quantize(charOxygen, 20f) * 7;
                sig = sig * 31 + Quantize(atm.AirDensity, 20f) + Quantize(atm.Result, 20f) * 7;
                sig = sig * 31 + Quantize(effectiveAtmosphere, 20f);
                sig = sig * 31 + (weather != null ? weather.GetHashCode() : 0);
                if (hasEnv)
                {
                    sig = sig * 31 + Quantize(env.LocalAtmosphere, 20f);
                    sig = sig * 31 + Quantize(env.FinalMuffling, 20f);
                    sig = sig * 31 + Quantize(env.OpenFraction, 20f);
                    sig = sig * 31 + (env.SealedEstimate ? 1 : 0) + (env.OxygenRoomPresent ? 2 : 0) + (env.OxygenRoomAirtight ? 4 : 0) + (env.VanillaInside ? 8 : 0);
                    sig = sig * 31 + Quantize(env.OxygenRoomLevel, 20f) + Quantize(env.OxygenLevel, 20f) * 7;
                    sig = sig * 31 + (env.SealedSource != null ? env.SealedSource.GetHashCode() : 0);
                }
            }

            if (!keyframe && sig == _envSig)
                return;

            _envSig = sig;
            Json.Begin("env", now);
            if (keyframe)
                Json.B("key", true).S("local", DateTime.Now.ToString("HH:mm:ss", CultureInfo.InvariantCulture));

            Json.Obj("lis")
                .S("mode", listener.ModeName)
                .B("inside", listener.InsideShip)
                .B("seated", listener.SeatedInShip)
                .B("fallback", listener.VanillaFallback)
                .B("firstPerson", firstPerson)
                .I("grid", listener.GridEntityId)
                .S("room", listener.RoomName)
                .S("contact", listener.ContactSource)
                .S("move", listener.CharacterMovementState)
                .V("cam", listenerPosition);
            if (character != null)
                Json.V("char", characterPosition).N("camToChar", Vector3D.Distance(listenerPosition, characterPosition), 1);
            // Metres the listener was advanced this frame to undo the one-step camera lag (0 at rest / when off).
            Json.N("lagM", V2MotionLag.OffsetLength, 2);
            // Continuous feet/seat coupling (0..1) and whether the ship route is being kept alive by cabin air alone.
            Json.N("contactLevel", listener.ContactLevel, 2).B("inCabin", listener.InCabin);
            Json.Close();

            // What the GAME believes about the air (drives vanilla realistic sound: arcade/realistic cue choice,
            // helmet/cockpit effects).
            Json.Obj("game")
                .S("status", gameStatus)
                .B("realisticSound", realisticSound)
                .B("hasCharacter", character != null);
            if (character != null)
            {
                Json.N("envO2", envOxygen, 3)
                    .N("charO2", charOxygen, 3);
                if (hasOxygenComp)
                    Json.B("helmet", helmet).N("suitO2", suitOxygen, 2);
                Json.B("inCockpit", inCockpit);
                if (inCockpit)
                    Json.B("cockpitPressurized", cockpitPressurized);
            }

            if (vanillaShip)
                Json.B("shipInside", ship.InsideShip).S("shipRoom", ship.RoomName).S("shipSrc", ship.Source);
            if (weather != null)
                Json.S("weather", weather).N("weatherIntensity", weatherIntensity, 2);
            Json.Close();

            Json.Obj("planet")
                .B("near", atm.HasPlanet);
            if (atm.HasPlanet)
            {
                Json.S("name", atm.PlanetName)
                    .B("hasAtm", atm.HasAtmosphere)
                    .N("airDensity", atm.AirDensity, 3)
                    .N("o2Density", atm.OxygenDensity, 3)
                    .N("bodyDensity", atm.BodyDensity, 2)
                    .N("alt", atm.Altitude, 0)
                    .N("atmAlt", atm.AtmosphereAltitude, 0);
            }

            if (hasEnv)
                Json.N("gravity", env.NaturalGravityStrength, 2);
            Json.Close();

            // What the MOD computed and is muffling by.
            Json.Obj("mod")
                .N("extAtm", atm.Result, 3)
                .N("leadIn", atm.LeadIn, 2)
                .N("leadInCurve", atm.LeadInCurve, 3)
                .B("engineAtmOverride", atm.OverrideActive)
                .B("auxAtmOverride", settings.PlayerFilterAtmosphereOverrideEnabled)
                .N("effAtm", effectiveAtmosphere, 3)
                .N("pressureMuffle", 1f - effectiveAtmosphere, 3);
            // The shared interior-air decision: inside an airtight room (debounced), and that room's grid.
            if (V2PlayerEnvironmentTelemetry.TryGetInteriorAir(out float interiorAir, out bool interiorInRoom, out long interiorGridId))
                Json.B("inAirtightRoom", interiorInRoom).N("interiorAir", interiorAir, 3).I("interiorGrid", interiorGridId);
                Json.N("cockpitCabin", V2PlayerFilterRuntime.ResolveCockpitCabinAir(settings), 2);
                Json.N("rawAir", V2PlayerEnvironmentTelemetry.ListenerAirRaw, 3)
                    .N("pLevel", V2AirPressure.Level(interiorAir, settings), 3)
                    .N("pToneHz", V2AirPressure.ToneCutoff(interiorAir, settings.Filter2Frequency, settings), 0);
            if (hasEnv)
            {
                Json.N("localAtm", env.LocalAtmosphere, 3)
                    .B("o2Probe", env.OxygenProbeAvailable)
                    .S("o2Src", env.OxygenProbeSource)
                    .N("o2Local", env.OxygenLevel, 3)
                    .N("o2Room", env.OxygenRoomLevel, 3)
                    .N("roomFill", env.OxygenRoomFillLevel, 3)
                    .N("roomEnvO2", env.OxygenRoomEnvironment, 3)
                    .B("roomPresent", env.OxygenRoomPresent)
                    .B("roomAirtight", env.OxygenRoomAirtight)
                    .B("roomDirty", env.OxygenRoomDirty)
                    .B("vanillaInside", env.VanillaInside)
                    .B("sealed", env.SealedEstimate)
                    .S("sealedSrc", env.SealedSource)
                    .N("sealedExtra", env.SealedExtraMuffling, 3)
                    .N("cabinSeal", env.CabinSealedExtra, 3)
                    .N("open", env.OpenFraction, 3)
                    .N("winCov", env.WindowBoostCoverage, 2)
                    .N("aperture", env.ApertureFraction, 3)
                    .N("structOcc", env.StructuralOcclusion, 3)
                    .N("contMuff", env.ContinuousMuffling, 3)
                    .N("envMuff", env.FinalMuffling, 3)
                    .N("blockedM", env.WeightedBlockedMeters, 2)
                    .N("voxelM", env.VoxelBlockedMeters, 2)
                    .I("raysOpen", env.OpenRays)
                    .I("raysBlocked", env.BlockedRays)
                    .N("windExposure", env.WindExposure, 3)
                    .N("windAudible", env.WindAudibility, 3)
                    .B("planetEnv", env.PlanetEnvironmentAvailable)
                    .S("mode", env.ListenerMode);
                // Cave check (diagnostic): rock the straight-up sky ray measured (raw, before the voxel weight) vs how
                // far below the planet's natural surface the listener is. Underground with a flat-ish surface the two
                // should be close; vox far below depth means the sampler is missing rock that is there.
                Json.Obj("zenith")
                    .N("vox", env.ZenithRawVoxelMeters, 1)
                    .N("hit", env.ZenithRayDistance, 1)
                    .N("depth", ResolveDepthBelowSurface(listenerPosition), 1)
                    .I("err", env.VoxelProbeErrors);
                Json.Close();
            }

            Json.Close();

            if (hasEnv)
            {
                Json.Obj("rvb")
                    .B("on", settings.GlobalReverbEnabled)
                    .S("src", env.ReverbRoomSource)
                    .N("radius", env.ReverbRoomEquivalentRadius, 1)
                    .N("median", env.ReverbRoomMedianDistance, 1)
                    .N("closed", env.ReverbRoomClosedFraction, 2)
                    .N("decay", env.ReverbAutoDecaySeconds, 2)
                    .N("roomSize", env.ReverbAutoRoomSize, 2)
                    .Close();
            }

            Json.Obj("n")
                .I("S", _nSound).I("H", _nHud).I("M", _nMusic)
                .I("block", _nBlock).I("env", _nEnv).I("local", _nLocal).I("engine", _nEngine).I("ui", _nUi).I("none", _nNone)
                .I("controlled", _nControlled).I("muffled", _nMuffled)
                .Close();

            Json.Obj("flags")
                .B("playerFilter", settings.PlayerFilterEnabled)
                .B("env", settings.PlayerFilterEnvironmentEnabled)
                .B("block", settings.PlayerFilterBlockEnabled)
                .B("local", settings.PlayerFilterLocalEnabled)
                .Close();

            Json.N("ledgerMs", _lastTickCostMs, 2).N("ledgerMaxMs", _maxTickCostMs, 2);
            if (_droppedStarts > 0)
                Json.I("droppedStarts", _droppedStarts);
            Write(Json.End());
        }

        // ---- header / mark rows -----------------------------------------------------------------------------------

        private static void WriteLegendRow(double now)
        {
            Json.Begin("legend", now)
                .S("v", "voice state. id=playback id, k=S world/H hud/M music bus, vol*mul=out (what the engine plays), cat/why/detail=mod decision")
                .S("v.mod", "mod target for the voice: muff 0..1, hz=target cutoff, atm=atmosphere used, gain=volume gain, tgtMul=target multiplier, wroteHz=last cutoff written; block sounds with a structure path add airGain (direct air path), hullAir (hull -> surrounding air -> ear, follows pressure), contact (hull -> seat/feet), hullGain = louder of those two legs; gain = the loudest path; hullCpl = coupling to the source grid")
                .S("v.occ", "block occlusion breakdown: final muffle, cont=structure, path, preAir=before air-path merge, blockedM=metres of structure, air*=air-path route, room*=oxygen-room comparison, *Range/distGain=range scaling")
                .S("v.wrote", "last filter the MOD wrote to the voice in this playback (rate/6 = wide open). Not read back from the engine: that call can hang the game, so filters the game itself sets are not shown")
                .S("v.src", "emitter: ent/type/blk/name/grid, dist + rel = distance and offset from the game's camera (the engine's own camera-relative emitter position), realistic=game chose the realistic cue, gameFx=vanilla helmet/cockpit effect the game would apply")
                .S("env.lis", "listener: mode, contact source, contactLevel = continuous feet/seat coupling 0..1, inCabin = ship route kept alive by cabin air only, lagM = one-frame camera lag correction, camToChar")
                .S("env.game", "what the game thinks: status void|ship-or-station|atmosphere (MyAtmosphereDetectorComponent), envO2/charO2, helmet, cockpit")
                .S("env.planet", "raw planet values at the camera: airDensity (the game's own, drives thrusters/parachutes/void switch at 0.5), bodyDensity, o2Density, alt above average radius, atmAlt = height of this body's atmosphere")
                .S("env.mod", "what the mod uses: extAtm = airDensity blended toward leadInCurve by the leadIn setting (0 = exactly the game's value), o2Room = air of the listener's own room by the game's rule (airtight room: its fill level roomFill; otherwise roomEnvO2), localAtm = interiorAir (room-based: the airtight room's fill level when inAirtightRoom, else outside air; debounced + slew-limited), effAtm (after override), pressureMuffle=1-effAtm, sealing map (open/envMuff; winCov = dome fraction whose first barrier is a boosted window/panel)")
                .S("ve", "voice ended: dur seconds, seen=false means shorter than a ledger tick")
                .S("mark", "user bug marker; a capture file with the surrounding rows is in ../captures");
            Write(Json.End());
        }

        private static void WriteSettingsRow(double now, RealisticSoundPlusSettings settings)
        {
            Json.Begin("settings", now);
            try
            {
                PropertyInfo[] properties = typeof(RealisticSoundPlusSettings).GetProperties(BindingFlags.Instance | BindingFlags.Public);
                for (int i = 0; i < properties.Length; i++)
                {
                    PropertyInfo property = properties[i];
                    if (!property.CanRead || property.GetIndexParameters().Length != 0)
                        continue;

                    object value = property.GetValue(settings, null);
                    if (value == null)
                        continue;

                    if (value is bool flag)
                        Json.B(property.Name, flag);
                    else if (value is float single)
                        Json.N(property.Name, single, 4);
                    else if (value is double dbl)
                        Json.N(property.Name, dbl, 4);
                    else if (value is int integer)
                        Json.I(property.Name, integer);
                    else if (value is long lng)
                        Json.I(property.Name, lng);
                    else
                        Json.S(property.Name, Convert.ToString(value, CultureInfo.InvariantCulture));
                }
            }
            catch
            {
            }

            Write(Json.End());
        }

        private static void WriteDumpRow(double now)
        {
            Json.Begin("dump", now);
            AddDump("engineFilter", () => V2EngineFilterTelemetry.FormatSummary());
            AddDump("playerEnv", () => V2PlayerEnvironmentTelemetry.FormatSummary());
            AddDump("playerFilter", () => V2PlayerFilterRuntime.FormatSummary());
            AddDump("playerFilterSources", () => V2PlayerFilterRuntime.FormatSources(48));
            AddDump("auxSources", () => V2AuxSourceOcclusionTelemetry.FormatSources(48));
            AddDump("envAmbience", () => EnvironmentAmbiencePatch.FormatSummary());
            AddDump("reposition", () => V2BlockEmitterReposition.FormatSummary());
            AddDump("emitterBinding", () => RspDynamicAudioFilters.FormatEmitterBindingSummary());
            Write(Json.End());
        }

        private static void AddDump(string key, Func<string> producer)
        {
            try
            {
                Json.S(key, producer());
            }
            catch (Exception ex)
            {
                Json.S(key, "error: " + ex.Message);
            }
        }

        // ---- coverage report --------------------------------------------------------------------------------------

        private static CueStats GetStats(string cue, double now)
        {
            if (!Stats.TryGetValue(cue, out CueStats stats))
            {
                stats = new CueStats { Cue = cue, FirstTs = now, LastTs = now };
                Stats[cue] = stats;
            }

            return stats;
        }

        // Per-cue summary of the whole session so far: how often each sound played, how the mod categorised it, how
        // much of its playing time the mod was controlling/muffling it - and a "never controlled" list, which is the
        // direct answer to "which sounds does the mod ignore?". Rewritten every 30 s and at session end.
        private static void WriteCoverage(double now)
        {
            List<CueStats> sorted = new List<CueStats>(Stats.Values);
            sorted.Sort((left, right) => right.Ticks != left.Ticks ? right.Ticks.CompareTo(left.Ticks) : right.Plays.CompareTo(left.Plays));

            StringBuilder sb = new StringBuilder(16384);
            sb.Append("{\n");
            sb.Append("\"session\":");
            V2Json.AppendString(sb, V2SessionLog.Stamp ?? "?");
            sb.Append(",\n\"updatedTs\":").Append(now.ToString("0.#", CultureInfo.InvariantCulture));
            sb.Append(",\n\"updatedLocal\":");
            V2Json.AppendString(sb, DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture));
            sb.Append(",\n\"note\":");
            V2Json.AppendString(sb, "ticks are 0.25 s ledger samples while the cue was audible. controlledPct = share of ticks the mod was driving the voice; muffledPct = share with muffle > 0.10. decisions = ticks per mod verdict (category/reason:detail).");
            sb.Append(",\n\"cues\":[\n");
            for (int i = 0; i < sorted.Count; i++)
            {
                CueStats s = sorted[i];
                sb.Append("{\"cue\":");
                V2Json.AppendString(sb, s.Cue);
                sb.Append(",\"bus\":");
                V2Json.AppendString(sb, s.Kinds);
                sb.Append(",\"plays\":").Append(s.Plays);
                if (s.NullPlays > 0)
                    sb.Append(",\"refusedPlays\":").Append(s.NullPlays);
                sb.Append(",\"seconds\":").Append((s.Ticks * TickSeconds).ToString("0.#", CultureInfo.InvariantCulture));
                if (s.Ended > 0)
                    sb.Append(",\"avgDur\":").Append((s.DurationSum / s.Ended).ToString("0.##", CultureInfo.InvariantCulture));
                if (s.UnseenOneShots > 0)
                    sb.Append(",\"shortOneShots\":").Append(s.UnseenOneShots);
                sb.Append(",\"maxOut\":").Append(s.MaxOutput.ToString("0.###", CultureInfo.InvariantCulture));
                if (s.Ticks > 0)
                {
                    sb.Append(",\"controlledPct\":").Append((100.0 * s.ControlledTicks / s.Ticks).ToString("0", CultureInfo.InvariantCulture));
                    sb.Append(",\"muffledPct\":").Append((100.0 * s.MuffledTicks / s.Ticks).ToString("0", CultureInfo.InvariantCulture));
                }

                if (s.ControlledTicks > 0)
                {
                    sb.Append(",\"muffle\":[")
                        .Append(s.MuffleMin.ToString("0.##", CultureInfo.InvariantCulture)).Append(',')
                        .Append((s.MuffleSum / s.ControlledTicks).ToString("0.##", CultureInfo.InvariantCulture)).Append(',')
                        .Append(s.MuffleMax.ToString("0.##", CultureInfo.InvariantCulture)).Append(']');
                }

                sb.Append(",\"decisions\":{");
                bool firstDecision = true;
                foreach (KeyValuePair<string, int> pair in s.Decisions)
                {
                    if (!firstDecision)
                        sb.Append(',');
                    firstDecision = false;
                    V2Json.AppendString(sb, pair.Key);
                    sb.Append(':').Append(pair.Value);
                }

                sb.Append("}}");
                sb.Append(i < sorted.Count - 1 ? ",\n" : "\n");
            }

            sb.Append("],\n\"neverControlled\":[");
            bool firstNever = true;
            for (int i = 0; i < sorted.Count; i++)
            {
                CueStats s = sorted[i];
                if (s.ControlledTicks > 0 || (s.Ticks == 0 && s.UnseenOneShots == 0))
                    continue;

                if (!firstNever)
                    sb.Append(',');
                firstNever = false;
                V2Json.AppendString(sb, s.Cue);
            }

            sb.Append("]\n}\n");
            V2SessionLog.WriteCoverage(sb.ToString());
        }

        // ---- helpers ----------------------------------------------------------------------------------------------

        private static void Write(string line)
        {
            V2SessionLog.Write(line);
        }

        private static void Bump(Dictionary<string, int> map, string key)
        {
            map.TryGetValue(key, out int count);
            map[key] = count + 1;
        }

        private static int Quantize(float value, float steps)
        {
            if (float.IsNaN(value) || float.IsInfinity(value))
                return int.MinValue;

            return (int)Math.Round(value * steps);
        }

        // ~1/6-octave steps, so a gliding cutoff re-rows a few times rather than every tick.
        private static int QuantizeLog(float hz)
        {
            if (float.IsNaN(hz) || hz <= 1f)
                return 0;

            return (int)Math.Round(Math.Log(hz, 2.0) * 6.0);
        }

        // Metres from the listener up to the nearest planet's NATURAL surface (its height map, which ignores digging):
        // positive underground, negative above ground, NaN away from a planet. Diagnostic for the cave reading.
        private static double ResolveDepthBelowSurface(Vector3D position)
        {
            try
            {
                if (position == Vector3D.Zero)
                    return double.NaN;

                MyPlanet planet = MyGamePruningStructure.GetClosestPlanet(position);
                if (planet == null || planet.MarkedForClose)
                    return double.NaN;

                Vector3D center = planet.PositionComp.GetPosition();
                Vector3D surface = planet.GetClosestSurfacePointGlobal(position);
                return (surface - center).Length() - (position - center).Length();
            }
            catch
            {
                return double.NaN;
            }
        }
    }
}
