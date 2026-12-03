using System;
using System.Collections.Generic;
using System.Globalization;
using System.Reflection;
using System.Text;
using RealisticSoundPlus.Patches;
using Sandbox.Game.Entities;
using Sandbox.Game.Entities.Cube;
using Sandbox.Game.World;
using Sandbox.ModAPI;
using VRage.Audio;
using VRageMath;

namespace RealisticSoundPlus.AudioEngineV2
{
    internal static class V2PlayerFilterRuntime
    {
        private static readonly TimeSpan UpdateInterval = TimeSpan.FromMilliseconds(50);
        private static readonly TimeSpan SampleLifetime = TimeSpan.FromSeconds(2);
        private const float FilterBypassMuffle = 0.10f;
        private const BindingFlags InstanceMembers = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        private static readonly Dictionary<IMySourceVoice, VoiceFilterSig> LastVoiceSignatures = new Dictionary<IMySourceVoice, VoiceFilterSig>();
        private static readonly Dictionary<IMySourceVoice, AuxFilterSmoothingState> FilterSmoothingStates = new Dictionary<IMySourceVoice, AuxFilterSmoothingState>();
        private static readonly Dictionary<IMySourceVoice, AuxVolumeSmoothingState> VolumeSmoothingStates = new Dictionary<IMySourceVoice, AuxVolumeSmoothingState>();
        private static readonly Dictionary<IMySourceVoice, float> BaseVoiceMultipliers = new Dictionary<IMySourceVoice, float>();
        private static readonly Dictionary<IMySourceVoice, float> BaseVoiceRawVolumes = new Dictionary<IMySourceVoice, float>();
        private static readonly Dictionary<IMySourceVoice, VoiceVolumeSig> LastVoiceVolumeSignatures = new Dictionary<IMySourceVoice, VoiceVolumeSig>();
        private static readonly Dictionary<Type, MemberInfo> RawVoiceVolumeMembers = new Dictionary<Type, MemberInfo>();
        private static readonly Dictionary<Type, HashSet<string>> RejectedRawVoiceVolumeMembers = new Dictionary<Type, HashSet<string>>();
        private static readonly HashSet<Type> RawVoiceVolumeMemberMisses = new HashSet<Type>();
        private static readonly HashSet<Type> RawVoiceVolumeMemberLogs = new HashSet<Type>();
        private static readonly HashSet<Type> RawVoiceVolumeWriteFailureLogs = new HashSet<Type>();
        private static readonly HashSet<Type> RawVoiceVolumeVerifyFailureLogs = new HashSet<Type>();
        private static readonly Dictionary<string, V2PlayerFilterSample> Samples = new Dictionary<string, V2PlayerFilterSample>(StringComparer.OrdinalIgnoreCase);
        private static DateTime _lastUpdateUtc = DateTime.MinValue;
        private static DateTime _lastLogUtc = DateTime.MinValue;
        private static bool _wasEnabled;

        // ---- Sound-ledger decision trail -------------------------------------------------------------------------
        // What this runtime decided for each voice on its last pass, and WHY - including the voices it declined to
        // touch, which previously vanished without a trace. Only recorded while the ledger is active (debug logging
        // on), so normal play pays nothing. The classify path leaves its verdict in these thread-static scratch
        // fields (the bind-time pre-filter can run the same classify on another thread).
        internal struct VoiceDecision
        {
            public double Ts;            // V2SessionLog.Now when decided
            public string Category;      // block | env | local | engine | ui | none
            public string Reason;        // which rule claimed or rejected the voice
            public string Detail;        // why that rule's calculation failed, when it did
            public bool HasSample;       // true = the mod is controlling this voice (Sample is valid)
            public V2PlayerFilterSample Sample;
            public bool HasAux;          // block occlusion breakdown available
            public V2AuxSourceOcclusionSample Aux;
            public int WroteHz;          // last cutoff this runtime wrote to the voice (0 = none tracked)
        }

        private static readonly Dictionary<IMySourceVoice, VoiceDecision> Decisions = new Dictionary<IMySourceVoice, VoiceDecision>();
        private static readonly List<IMySourceVoice> DecisionScratch = new List<IMySourceVoice>();
        [ThreadStatic] private static string _dCategory;
        [ThreadStatic] private static string _dReason;
        [ThreadStatic] private static string _dDetail;
        [ThreadStatic] private static bool _dHasAux;
        [ThreadStatic] private static V2AuxSourceOcclusionSample _dAux;

        public static bool TryGetDecision(IMySourceVoice voice, out VoiceDecision decision)
        {
            if (voice == null)
            {
                decision = default(VoiceDecision);
                return false;
            }

            return Decisions.TryGetValue(voice, out decision);
        }

        public static void PurgeDecisions(double olderThanTs)
        {
            if (Decisions.Count == 0)
                return;

            DecisionScratch.Clear();
            foreach (KeyValuePair<IMySourceVoice, VoiceDecision> pair in Decisions)
            {
                if (pair.Value.Ts < olderThanTs)
                    DecisionScratch.Add(pair.Key);
            }

            for (int i = 0; i < DecisionScratch.Count; i++)
                Decisions.Remove(DecisionScratch[i]);
            DecisionScratch.Clear();
        }

        private static void RecordDecision(IMySourceVoice voice, bool hasSample, ref V2PlayerFilterSample sample)
        {
            VoiceDecision decision = new VoiceDecision
            {
                Ts = V2SessionLog.Now,
                Category = _dCategory ?? "none",
                Reason = _dReason ?? "?",
                Detail = _dDetail,
                HasSample = hasSample,
                HasAux = hasSample && _dHasAux,
                WroteHz = LastVoiceSignatures.TryGetValue(voice, out VoiceFilterSig sig) ? sig.FreqHz : 0
            };
            if (hasSample)
                decision.Sample = sample;
            if (decision.HasAux)
                decision.Aux = _dAux;
            Decisions[voice] = decision;
        }

        public static void Reset()
        {
            Decisions.Clear();
            ClearTrackedVoices();
            LastVoiceSignatures.Clear();
            FilterSmoothingStates.Clear();
            VolumeSmoothingStates.Clear();
            BaseVoiceMultipliers.Clear();
            BaseVoiceRawVolumes.Clear();
            LastVoiceVolumeSignatures.Clear();
            RawVoiceVolumeMembers.Clear();
            RejectedRawVoiceVolumeMembers.Clear();
            RawVoiceVolumeMemberMisses.Clear();
            RawVoiceVolumeMemberLogs.Clear();
            RawVoiceVolumeWriteFailureLogs.Clear();
            RawVoiceVolumeVerifyFailureLogs.Clear();
            Samples.Clear();
            _lastUpdateUtc = DateTime.MinValue;
            _lastLogUtc = DateTime.MinValue;
            _wasEnabled = false;
        }

        public static void Update()
        {
            DateTime now = DateTime.UtcNow;
            if (UpdateInterval > TimeSpan.Zero && now - _lastUpdateUtc < UpdateInterval)
                return;

            _lastUpdateUtc = now;
            RealisticSoundPlusSettings settings = SettingsManager.Current;
            if (MyAudio.Static == null)
                return;

            MyPlayedSounds played = MyAudio.Static.GetCurrentlyPlayedSounds();
            if (!settings.PlayerFilterEnabled)
            {
                if (_wasEnabled)
                    ClearTrackedVoices();
                _wasEnabled = false;
                PurgeSamples();
                return;
            }

            _wasEnabled = true;
            UpdateHelmetBlend(now);
            try
            {
                var detector = MySession.Static?.LocalCharacter?.AtmosphereDetectorComp;
                RspDynamicAudioFilters.GameListenerInVoid = detector != null && detector.InVoid;
            }
            catch
            {
            }

            ProcessVoices(played.Sound, settings, now);
            if (ShouldProcessHudVoices(settings))
                ProcessVoices(played.Hud, settings, now);
            PurgeSamples();
            LogIfDue();
        }

        private static bool ShouldProcessHudVoices(RealisticSoundPlusSettings settings)
        {
            if (settings == null || !settings.PlayerFilterLocalEnabled)
                return false;

            if (MyAPIGateway.Session == null)
                return false;

            return V2PlayerEnvironmentTelemetry.TryGetLatest(out V2PlayerEnvironmentSample env) && env.Valid;
        }

        public static string FormatSummary()
        {
            PurgeSamples();
            int env = 0;
            int block = 0;
            int local = 0;
            float strongest = 0f;
            // Aggregate block-bus level: sum and peak of the per-voice effective output across all block voices. The
            // individual reverb/filter paths are each clamped, so an overload ("distortion builds, then cuts out with
            // lots of loud blocks") can only come from many voices SUMMING. blkSum >> 1 = level-driven (the sum is
            // clipping the shared bus); a high block COUNT with a modest blkSum points at voice/CPU starvation instead.
            float blockSum = 0f;
            float blockPeak = 0f;
            V2PlayerFilterSample strongestSample = default(V2PlayerFilterSample);

            foreach (V2PlayerFilterSample sample in Samples.Values)
            {
                switch (sample.Category)
                {
                    case "env": env++; break;
                    case "block":
                        block++;
                        float output = sample.EffectiveOutput;
                        if (output > 0f)
                            blockSum += output;
                        if (output > blockPeak)
                            blockPeak = output;
                        break;
                    case "local": local++; break;
                }

                if (sample.Score >= strongest)
                {
                    strongest = sample.Score;
                    strongestSample = sample;
                }
            }

            if (env + block + local == 0)
                return "No player-filtered voices observed yet.";

            RealisticSoundPlusSettings settings = SettingsManager.Current;
            return string.Format(
                CultureInfo.InvariantCulture,
                "env={0} block={1} local={2} blkOut={16:0.00}sum/{17:0.00}pk auxAtm={3} envFloor={4:0.00} envCut={14:0}Hz smooth={15:0}ms volW={11:0.00}/{12:0.00}/{13:0.00} strongest={5}/{6} muff={7:0.00} freq={8:0}Hz q={9:0.00} gain={10:0.00}",
                env,
                block,
                local,
                settings.PlayerFilterAtmosphereOverrideEnabled ? settings.PlayerFilterAtmosphereOverride.ToString("0.00", CultureInfo.InvariantCulture) : "real",
                settings.PlayerFilterEnvironmentMinGain,
                strongestSample.Category ?? "?",
                Trim(strongestSample.CueName, 24),
                strongestSample.Muffle,
                strongestSample.Frequency,
                strongestSample.Q,
                strongestSample.VolumeGain,
                settings.PlayerFilterEnvironmentVolumeMuffleWeight,
                settings.PlayerFilterBlockVolumeMuffleWeight,
                settings.PlayerFilterLocalVolumeMuffleWeight,
                settings.PlayerFilterEnvironmentMuffledFrequency,
                settings.PlayerFilterSmoothingMs,
                blockSum,
                blockPeak);
        }

        public static string FormatSources(int maxLines)
        {
            PurgeSamples();
            if (Samples.Count == 0)
                return "cat  cue  muff  freq  q  atm  dist range gain raw base target out/req car";

            List<V2PlayerFilterSample> sorted = new List<V2PlayerFilterSample>(Samples.Values);
            sorted.Sort((left, right) => right.Score.CompareTo(left.Score));

            StringBuilder builder = new StringBuilder();
            builder.Append("cat cue                 muff  freq   q   atm  dist range        gain raw base target out/req car");
            int count = Math.Min(maxLines, sorted.Count);
            for (int i = 0; i < count; i++)
            {
                V2PlayerFilterSample sample = sorted[i];
                builder.AppendLine();
                builder.AppendFormat(
                    CultureInfo.InvariantCulture,
                    "{0,-5}{1,-20} {2:0.00} {3,5:0} {4:0.00} {5:0.00} {6,4:0} {15,-11} {7:0.00} {8:0.00}/{9:0.00} {10:0.00} {11:0.00} {12:0.00}/{13:0.00} {14}",
                    sample.Category ?? "?",
                    Trim(sample.CueName, 19),
                    sample.Muffle,
                    sample.Frequency,
                    sample.Q,
                    sample.LocalAtmosphere,
                    sample.Distance,
                    sample.VolumeGain,
                    sample.VoiceVolume,
                    sample.VoiceMultiplier,
                    sample.BaseVoiceMultiplier,
                    sample.TargetMultiplier,
                    sample.EffectiveOutput,
                    sample.RequestedOutput,
                    sample.EnvironmentCarrierForced ? "F" : sample.EnvironmentCarrierUnavailable ? "!" : "-",
                    FormatRange(sample));
            }

            return builder.ToString();
        }

        public static string FormatEnvironmentLiveReadout()
        {
            if (!V2PlayerEnvironmentTelemetry.TryGetLatest(out V2PlayerEnvironmentSample env))
                return "Coverage: --  Muffled: --  Volume: --";

            RealisticSoundPlusSettings settings = SettingsManager.Current;
            float localAtmosphere = GetEffectiveAtmosphere(env.LocalAtmosphere, settings);
            float pressureMuffle = 1f - Clamp01(localAtmosphere);
            float muffle = Combine(env.FinalMuffling, pressureMuffle);
            float volume = CalculateEnvironmentGain(env, localAtmosphere, muffle, settings, false);
            float coverage = Clamp01(1f - env.OpenFraction);

            return string.Format(
                CultureInfo.InvariantCulture,
                "Coverage: {0:0}%    Muffled: {1:0}%    Volume: {2:0}%",
                coverage * 100f,
                muffle * 100f,
                volume * 100f);
        }

        private static string FormatRange(V2PlayerFilterSample sample)
        {
            if (!string.Equals(sample.Category, "block", StringComparison.OrdinalIgnoreCase) || sample.EffectiveRange <= 0.5f)
                return "-";

            return string.Format(
                CultureInfo.InvariantCulture,
                "{0:0}/{1:0}{2}",
                sample.VanillaMaxDistance,
                sample.EffectiveRange,
                sample.CustomRangeApplied ? "*" : "");
        }

        private static void ProcessVoices(List<IMySourceVoice> voices, RealisticSoundPlusSettings settings, DateTime now)
        {
            if (voices == null || voices.Count == 0)
                return;

            bool ledger = V2SoundLedger.Active;
            for (int i = 0; i < voices.Count; i++)
            {
                IMySourceVoice voice = voices[i];
                if (voice == null || !voice.IsValid || !voice.IsPlaying)
                    continue;
                if (V2ReverbDiagnosticPing.IsOwnedWetVoice(voice))
                    continue;

                string cueName = voice.CueEnum.ToString();
                float baseMultiplier = BaseVoiceMultipliers.TryGetValue(voice, out float trackedBase)
                    ? trackedBase
                    : voice.VolumeMultiplier;
                float score = Math.Max(0f, voice.Volume * baseMultiplier);
                bool possibleEnvironment = settings.PlayerFilterEnvironmentEnabled && V2AuxCueClassifier.IsEnvironmentCue(cueName);
                if (string.IsNullOrWhiteSpace(cueName) || cueName == "NullOrEmpty" || (score <= 0.001f && !possibleEnvironment))
                {
                    if (ledger)
                    {
                        _dCategory = "none";
                        _dReason = "zero-volume";
                        _dDetail = null;
                        V2PlayerFilterSample none = default(V2PlayerFilterSample);
                        RecordDecision(voice, false, ref none);
                    }
                    continue;
                }

                if (!TryClassifyAndCalculate(voice, cueName, score, settings, out V2PlayerFilterSample sample))
                {
                    if (ledger)
                        RecordDecision(voice, false, ref sample);
                    // A block sound that has just lost its emitter is one the game is stopping or cross-fading out
                    // (it restarts every block sound when the visor or the void/air state changes). Releasing it
                    // here put the dying voice back to full volume and a wide-open filter for its last second - an
                    // 11x jump on the hydrogen engines in Pete's mark. Keep its last values until it stops.
                    if (IsLosingBlockEmitter(voice))
                    {
                        RspDynamicAudioFilters.MarkFilterOwned(voice);
                        continue;
                    }

                    ClearVoiceControlsIfTracked(voice, settings);
                    continue;
                }

                if (string.Equals(_dReason, "action-cue-no-emitter", StringComparison.Ordinal) && IsLosingBlockEmitter(voice))
                {
                    // Same situation for an action cue (ship drill): do not re-treat the dying voice as a
                    // player-local sound.
                    if (ledger)
                        RecordDecision(voice, false, ref sample);
                    RspDynamicAudioFilters.MarkFilterOwned(voice);
                    continue;
                }

                sample.VoiceVolume = voice.Volume;
                sample.VoiceMultiplier = voice.VolumeMultiplier;
                sample.UpdatedUtc = now;
                // Feed the block per-voice muffle AND the muffle-driven volume gain to the per-voice reverb (block-
                // source feature) so its dry/wet split rides the SAME air-path muffle envelope as the biquad, and its
                // wet can be compensated for the occlusion volume drop (distance gain is intentionally excluded).
                if (string.Equals(sample.Category, "block", StringComparison.OrdinalIgnoreCase))
                    V2GlobalReverbRuntime.ReportBlockMuffle(voice, sample.Muffle, sample.MuffleVolumeGain);
                if (sample.Muffle > FilterBypassMuffle)
                    sample.Applied = ApplyFilterIfChanged(voice, settings.Filter2Type, sample.Frequency, sample.Q, sample.Category);
                else if (LastVoiceSignatures.ContainsKey(voice))
                    // Below the bypass threshold, glide the cutoff back toward clear through the SAME smoothing
                    // path instead of hard-snapping it wide open (which also deleted the smoothing state).
                    // Hard-clearing here is what turned every brief occlusion dip into an instant audible jump;
                    // gliding keeps muffle/clear transitions continuous. Genuine release happens when the voice
                    // stops being a block candidate (ClearVoiceControlsIfTracked above).
                    sample.Applied = ApplyFilterIfChanged(voice, settings.Filter2Type, RspDynamicAudioFilters.MaxFilterFrequency, settings.Filter2Q, sample.Category);
                else
                    ClearVoiceFilterIfTracked(voice, settings);

                // While this runtime is writing a filter for the voice it owns that filter: the game's per-frame
                // effect write (helmet low-pass, realShipFilter) is skipped / kept as a ceiling.
                if (LastVoiceSignatures.ContainsKey(voice))
                    RspDynamicAudioFilters.MarkFilterOwned(voice);

                if (ApplyVolumeIfNeeded(voice, ref sample))
                    sample.Applied = true;

                Samples[BuildKey(sample)] = sample;
                if (ledger)
                    RecordDecision(voice, true, ref sample);
            }
        }

        // The classification order below is first-match-wins. Every exit records which rule claimed (or rejected)
        // the voice in the _d* scratch fields so the sound ledger can show the decision; the logic itself is unchanged.
        private static bool TryClassifyAndCalculate(IMySourceVoice voice, string cueName, float score, RealisticSoundPlusSettings settings, out V2PlayerFilterSample sample)
        {
            sample = default(V2PlayerFilterSample);
            _dCategory = "none";
            _dReason = null;
            _dDetail = null;
            _dHasAux = false;
            if (V2AuxCueClassifier.IsNonWorldCue(cueName) && !V2AuxCueClassifier.IsImmersiveUiCue(cueName))
            {
                _dCategory = "ui";
                _dReason = "ui-cue";
                return false;
            }

            if (V2AuxCueClassifier.IsEngineCue(cueName))
            {
                _dCategory = "engine";
                _dReason = "engine-cue";
                return false;
            }

            bool controllableActionCue = V2AuxCueClassifier.IsControllableActionCue(cueName);
            if (settings.PlayerFilterBlockEnabled
                && controllableActionCue
                && TryCalculatePhysicalBlockEmitter(voice, cueName, score, settings, out sample))
            {
                _dCategory = "block";
                _dReason = "action-cue+emitter";
                _dDetail = null;
                return true;
            }

            if (settings.PlayerFilterLocalEnabled && V2AuxCueClassifier.IsPlayerLocalCue(cueName))
            {
                _dCategory = "local";
                _dReason = "player-cue";
                _dDetail = null;
                if (TryCalculatePlayerLocal(voice, cueName, score, settings, true, out sample))
                    return true;

                _dDetail = _dDetail ?? "air-full-nothing-to-muffle";
                return false;
            }

            // Weather played from an emitter that is not a block (weather mods play their wind loops from the
            // player's own character: Stormwall_WindHeavy / _WindLight in Pete's mark of 2026-12-01) is the world
            // outside, not a machine standing next to the listener. Left to the physical-emitter rule below it was
            // judged "block, same room, nothing in the way" and stayed wide open inside a sealed room while the
            // game's own ambience next to it was muffled to 58 Hz.
            if (settings.PlayerFilterEnvironmentEnabled
                && V2AuxCueClassifier.IsEnvironmentCue(cueName)
                && !IsPlayedFromBlock(voice))
            {
                _dCategory = "env";
                _dReason = "env-cue-off-block";
                _dDetail = null;
                return TryCalculateEnvironment(cueName, score, settings, out sample);
            }

            if (settings.PlayerFilterBlockEnabled && TryCalculatePhysicalBlockEmitter(voice, cueName, score, settings, out sample))
            {
                _dCategory = "block";
                _dReason = "physical-emitter";
                _dDetail = null;
                return true;
            }

            bool blockCueNeedsResolvedSource = V2AuxCueClassifier.IsKnownBlockCueButNeedsPhysicalSource(cueName);
            if (blockCueNeedsResolvedSource)
            {
                // _dDetail still holds why the physical-emitter attempt above failed (no emitter / bad position / ...).
                _dCategory = "block";
                _dReason = settings.PlayerFilterBlockEnabled ? "block-cue-needs-emitter" : "block-filter-off";
                return false;
            }

            if (settings.PlayerFilterLocalEnabled && controllableActionCue)
            {
                _dCategory = "local";
                _dReason = "action-cue-no-emitter";
                _dDetail = null;
                if (TryCalculatePlayerLocal(voice, cueName, score, settings, false, out sample))
                    return true;

                _dDetail = "air-full-nothing-to-muffle";
                return false;
            }

            if (settings.PlayerFilterEnvironmentEnabled && V2AuxCueClassifier.IsEnvironmentCue(cueName))
            {
                _dCategory = "env";
                _dReason = "env-cue";
                _dDetail = null;
                return TryCalculateEnvironment(cueName, score, settings, out sample);
            }

            // Nothing claimed it. _dDetail keeps the physical-emitter failure (the usual reason a world sound falls
            // through); when a matching rule exists but its feature toggle is off, say so instead.
            _dReason = "unclassified";
            if (V2SoundLedger.Active)
            {
                if (!settings.PlayerFilterEnvironmentEnabled && V2AuxCueClassifier.IsEnvironmentCue(cueName))
                    _dReason = "env-filter-off";
                else if (!settings.PlayerFilterLocalEnabled && (controllableActionCue || V2AuxCueClassifier.IsPlayerLocalCue(cueName)))
                    _dReason = "local-filter-off";
                else if (!settings.PlayerFilterBlockEnabled)
                    _dReason = "block-filter-off";
            }

            return false;
        }

        private static bool TryCalculatePhysicalBlockEmitter(IMySourceVoice voice, string cueName, float score, RealisticSoundPlusSettings settings, out V2PlayerFilterSample sample)
        {
            sample = default(V2PlayerFilterSample);
            if (!RspDynamicAudioFilters.TryResolveEmitter(voice, out MyEntity3DSoundEmitter emitter))
            {
                _dDetail = "no-emitter";
                return false;
            }

            if (!IsReliablePhysicalEmitter(emitter))
            {
                _dDetail = "emitter-position-invalid";
                return false;
            }

            if (!TryCalculateBlock(cueName, score, settings, emitter, out sample))
            {
                _dDetail = "occlusion-calc-failed";
                return false;
            }

            V2BlockSoundSourceResolver.RecordPhysicalEmitterBlock();
            return true;
        }

        // True when the voice's emitter belongs to a block or a grid (a sound block playing a wind sample stays a
        // block sound). No emitter, or one on a character / floating object / nothing, is not a block.
        private static bool IsPlayedFromBlock(IMySourceVoice voice)
        {
            if (!RspDynamicAudioFilters.TryResolveEmitter(voice, out MyEntity3DSoundEmitter emitter) || emitter == null)
                return false;

            VRage.ModAPI.IMyEntity entity = emitter.Entity;
            return entity is VRage.Game.ModAPI.IMyCubeBlock || entity is VRage.Game.ModAPI.IMyCubeGrid;
        }

        private static bool IsReliablePhysicalEmitter(MyEntity3DSoundEmitter emitter)
        {
            if (emitter == null)
                return false;

            Vector3D source = emitter.SourcePosition;
            return source != Vector3D.Zero
                && !double.IsNaN(source.X)
                && !double.IsNaN(source.Y)
                && !double.IsNaN(source.Z)
                && !double.IsInfinity(source.X)
                && !double.IsInfinity(source.Y)
                && !double.IsInfinity(source.Z);
        }

        private static bool TryCalculateEnvironment(string cueName, float score, RealisticSoundPlusSettings settings, out V2PlayerFilterSample sample)
        {
            sample = default(V2PlayerFilterSample);
            if (!V2PlayerEnvironmentTelemetry.TryGetLatest(out V2PlayerEnvironmentSample env))
            {
                _dDetail = "no-env-sample";
                return false;
            }
            if (!ShouldFilterEnvironmentVoice(score, env))
            {
                _dDetail = "env-not-applicable";
                return false;
            }

            float localAtmosphere = GetEffectiveAtmosphere(env.LocalAtmosphere, settings);
            float pressureMuffle = 1f - Clamp01(localAtmosphere);
            float occlusionMuffle = Clamp01(env.FinalMuffling);
            // 0..1 "how muffled" indicator (gates the filter write); level and tone below come from the two
            // causes separately - walls through the env sliders, air through V2AirPressure.
            float muffle = Combine(occlusionMuffle, pressureMuffle);
            bool vanillaSuppressed = score <= 0.001f;
            if (muffle <= FilterBypassMuffle)
            {
                if (!vanillaSuppressed || settings.PlayerFilterEnvironmentMinGain <= 0f)
                {
                    _dDetail = "below-bypass-nothing-to-muffle";
                    return false;
                }

                if (vanillaSuppressed && settings.PlayerFilterEnvironmentMinGain > 0f)
                {
                    muffle = 1f;
                    occlusionMuffle = 1f;
                }
            }

            sample = new V2PlayerFilterSample
            {
                Category = "env",
                CueName = cueName,
                Score = score,
                Distance = 0f,
                Muffle = muffle,
                OcclusionMuffle = occlusionMuffle,
                Frequency = V2AirPressure.SeriesCutoff(
                    BlendCutoff(settings.Filter2Frequency, settings.PlayerFilterEnvironmentMuffledFrequency, occlusionMuffle),
                    V2AirPressure.ToneCutoff(localAtmosphere, settings.Filter2Frequency, settings),
                    settings.Filter2Frequency),
                Q = settings.Filter2Q,
                LocalAtmosphere = localAtmosphere,
                OpenFraction = env.OpenFraction,
                VolumeGain = CalculateEnvironmentGain(env, localAtmosphere, occlusionMuffle, settings, vanillaSuppressed)
            };
            return true;
        }

        private static bool ShouldFilterEnvironmentVoice(float score, V2PlayerEnvironmentSample env)
        {
            if (!env.Valid)
                return false;

            return env.PlanetEnvironmentAvailable
                || score > 0.001f
                || env.WindAudibility > 0.001f
                || env.WindExposure > 0.001f;
        }

        private static bool TryCalculateBlock(string cueName, float score, RealisticSoundPlusSettings settings, MyEntity3DSoundEmitter emitter, out V2PlayerFilterSample sample)
        {
            sample = default(V2PlayerFilterSample);
            if (!V2AuxSourceOcclusionTelemetry.TryCalculate("S", cueName, score, emitter, out V2AuxSourceOcclusionSample aux))
                return false;

            _dAux = aux;
            _dHasAux = true;
            float localAtmosphere = GetEffectiveAtmosphere(aux.LocalAtmosphere, settings);
            float pressureMuffle = 1f - Clamp01(localAtmosphere);
            float occlusionMuffle = Clamp01(aux.FinalMuffling);
            // 0..1 "how muffled" indicator: gates the filter write and drives the per-voice reverb split. The actual
            // level and tone of the air path come from the two causes separately - walls through the block sliders
            // (Block Volume Muffle, Direct Muffled Cutoff), air through V2AirPressure - each applied exactly once.
            float muffle = Combine(occlusionMuffle, pressureMuffle);

            // Two paths to the ear. AIR: what the occlusion/pressure model above describes. STRUCTURE: the same
            // machine heard through the hull the listener is touching (seat, feet) or through the air of a
            // pressurised room on that hull - the block-sound counterpart of the engine hull path, with its own
            // level, cutoff and range because block samples have far less sub-bass than thrusters. One low-pass per
            // voice cannot play both, so: level = the louder path; cutoff = the air path's while it is at least as
            // loud as the hull path, sliding to the hull cutoff as the air path falls below it (vacuum, thick walls).
            float muffleVolumeGain = CalculateMuffleVolumeGain(occlusionMuffle, settings.PlayerFilterBlockVolumeMuffleWeight)
                * V2AirPressure.Level(localAtmosphere, settings);
            float airGain = aux.EstimatedGain * muffleVolumeGain;
            float airFrequency = V2AirPressure.SeriesCutoff(
                BlendCutoff(settings.Filter2Frequency, settings.PlayerFilterBlockMuffledFrequency, occlusionMuffle),
                V2AirPressure.ToneCutoff(localAtmosphere, settings.Filter2Frequency, settings),
                settings.Filter2Frequency);
            // Structure-borne legs (see ResolveBlockHullLegs). The air leg follows the pressure of the air around
            // the listener - the enclosed-cockpit cabin counts as that air - so a machine behind a wall fades and
            // dulls as the room empties, down to the contact leg alone in vacuum.
            float hullAirPressure = Math.Max(localAtmosphere, ResolveCockpitCabinAir(settings));
            ResolveBlockHullLegs(emitter, aux.Distance, hullAirPressure, settings, out float hullAirGain, out float contactGain, out float hullCoupling);
            float hullGain = Math.Max(hullAirGain, contactGain);
            float finalGain = airGain;
            float finalFrequency = airFrequency;
            CombinePath(ref finalGain, ref finalFrequency, hullAirGain,
                Clamp(settings.PlayerFilterBlockHullFrequency, RspDynamicAudioFilters.MinFilterFrequency, RspDynamicAudioFilters.MaxFilterFrequency));
            CombinePath(ref finalGain, ref finalFrequency, contactGain,
                Clamp(settings.PlayerFilterBlockContactFrequency, RspDynamicAudioFilters.MinFilterFrequency, RspDynamicAudioFilters.MaxFilterFrequency));
            // The cutoff write is gated on Muffle; make sure a hull-dominated voice still gets its filter.
            if (hullGain > airGain && muffle <= FilterBypassMuffle)
                muffle = FilterBypassMuffle + 0.01f;

            // Helmet closed: one more low-pass in the chain, on whatever reaches the ear.
            if (_helmetBlend > 0.001f && settings.PlayerFilterHelmetCutoff < settings.Filter2Frequency)
            {
                float withHelmet = V2AirPressure.SeriesCutoff(finalFrequency, settings.PlayerFilterHelmetCutoff, settings.Filter2Frequency);
                finalFrequency = BlendCutoff(finalFrequency, withHelmet, _helmetBlend);
                if (muffle <= FilterBypassMuffle)
                    muffle = FilterBypassMuffle + 0.01f;
            }

            sample = new V2PlayerFilterSample
            {
                Category = "block",
                CueName = cueName,
                Score = score,
                SourcePosition = aux.SourcePosition,
                EntityWorldPosition = TryGetEntityWorldPosition(emitter),
                SourceEntityId = emitter.Entity?.EntityId ?? 0L,
                Distance = aux.Distance,
                Muffle = muffle,
                Frequency = finalFrequency,
                Q = settings.Filter2Q,
                LocalAtmosphere = localAtmosphere,
                OpenFraction = aux.OpenFraction,
                VanillaMaxDistance = aux.VanillaMaxDistance,
                EffectiveRange = aux.EffectiveRange,
                RangeScale = aux.RangeScale,
                CustomRangeApplied = aux.CustomRangeApplied,
                VolumeGain = finalGain,
                OcclusionMuffle = occlusionMuffle,
                MuffleVolumeGain = muffleVolumeGain,
                AirGain = airGain,
                HullGain = hullGain,
                HullAirGain = hullAirGain,
                ContactGain = contactGain,
                HullCoupling = hullCoupling
            };
            return true;
        }

        // One more path to the ear, folded into the running (level, cutoff) pair. One low-pass per voice cannot play
        // two paths, so: level = the louder; cutoff = the brighter path's while it is at least as loud as the darker
        // one, sliding to the darker path's cutoff as the brighter one falls below it (PathShare, in decibels).
        private static void CombinePath(ref float gain, ref float frequency, float otherGain, float otherFrequency)
        {
            if (otherGain <= 0.0005f)
                return;

            if (gain <= 0.0005f)
            {
                gain = otherGain;
                frequency = otherFrequency;
                return;
            }

            frequency = frequency >= otherFrequency
                ? BlendCutoff(otherFrequency, frequency, PathShare(gain, otherGain))
                : BlendCutoff(frequency, otherFrequency, PathShare(otherGain, gain));
            gain = Math.Max(gain, otherGain);
        }

        // The two structure-borne legs of a block sound on a hull the listener is coupled to
        // (V2EngineFilterModel.ResolveHullLegs), both fading to zero at Block Hull Range:
        //   hullAir - hull -> the air around the listener -> ear: Block Hull Path x that air's level
        //             (V2AirPressure). Heard at Block Hull Cutoff. Gone in vacuum.
        //   contact - hull -> body through the seat or feet: Block Contact Path. Heard at Block Contact Cutoff.
        //             Independent of air: this is what is left in vacuum.
        // Before the split there was one leg at Block Hull Path regardless of air, so a machine behind a wall
        // sounded identical in a pressurised room and in vacuum (Pete's mark of 2026-12-01: 24 of 30 block sounds
        // unchanged, total block output -0.5 dB).
        private static void ResolveBlockHullLegs(MyEntity3DSoundEmitter emitter, float distance, float airPressure, RealisticSoundPlusSettings settings, out float hullAirGain, out float contactGain, out float coupling)
        {
            hullAirGain = 0f;
            contactGain = 0f;
            coupling = 0f;
            float hullWeight = settings.PlayerFilterBlockHullWeight;
            float contactWeight = settings.PlayerFilterBlockContactWeight;
            if ((hullWeight <= 0f && contactWeight <= 0f) || emitter == null)
                return;

            long gridId = 0L;
            try
            {
                if (emitter.Entity is MyCubeBlock block)
                    gridId = block.CubeGrid != null ? block.CubeGrid.EntityId : 0L;
                else if (emitter.Entity is MyCubeGrid grid)
                    gridId = grid.EntityId;
            }
            catch
            {
                return;
            }

            if (gridId == 0L)
                return;

            V2EngineFilterModel.ResolveHullLegs(AudioEngineV2Runtime.Listener, gridId, out float contact, out float room);
            coupling = Math.Max(contact, room);
            if (coupling <= 0.001f)
                return;

            float range = Math.Max(1f, settings.PlayerFilterBlockHullRange);
            float reach = (float)Math.Pow(Clamp01(1f - Math.Max(0f, distance) / range), 1.5);
            hullAirGain = Math.Max(0f, hullWeight) * room * V2AirPressure.Level(airPressure, settings) * reach;
            contactGain = Math.Max(0f, contactWeight) * contact * reach;
        }

        // Per-voice smoothing time. While the listener's pressure or the helmet blend is itself gliding, that glide
        // is the smoothing: follow it closely rather than stacking the full aux smoothing on top.
        private const float FollowSmoothingMs = 120f;
        private static DateTime _helmetMovedUtc = DateTime.MinValue;

        private static float ResolveVoiceSmoothingMs()
        {
            float smoothingMs = SettingsManager.Current?.PlayerFilterSmoothingMs ?? 1000f;
            if (V2PlayerEnvironmentTelemetry.ListenerAirMoving || DateTime.UtcNow - _helmetMovedUtc < TimeSpan.FromMilliseconds(400))
                smoothingMs = Math.Min(smoothingMs, FollowSmoothingMs);
            return smoothingMs;
        }

        // Enclosed-cockpit rule for the player's own sounds (menu / HUD clicks, suit sounds). The interior-air model
        // only knows airtight ROOMS on the gas grid; a one-seat cockpit has no room, so seated in one in space the
        // "air around the player" read 0 and those sounds were muffled to nothing. The game itself treats an enclosed
        // cockpit (block definition IsPressurized) as its own acoustic space regardless of its oxygen level
        // (MyEntity3DSoundEmitter: LowPassCockpit / LowPassCockpitNoOxy), so: seated in an enclosed cockpit with the
        // camera inside = the player's own sounds are heard in cabin air (x the Cockpit Cabin Air setting). The
        // outside seat camera does not count - there the listener really is out in the vacuum. Slew-limited so a
        // 1st/3rd person switch does not step a sound that is already playing.
        private static float _cockpitCabin;
        private static bool _cockpitEnclosed;
        private static DateTime _cockpitCabinUtc = DateTime.MinValue;
        private static DateTime _cockpitProbeUtc = DateTime.MinValue;
        private const float CockpitCabinSlewPerSecond = 4f;
        // Cabin dimensions of the cockpit last sat in (kept while the blend fades out).
        private static float _cockpitCabinRadius = 0.9f, _cockpitCabinNear = 0.5f, _cockpitCabinFar = 1.0f;
        // The usable cabin is smaller than the block's outer box (hull, canopy frame, consoles).
        private const float CockpitInteriorScale = 0.7f;

        // Reverb geometry for the enclosed-cockpit rule: returns the slewed 0..1 blend (0 = not in an enclosed
        // cockpit with the camera inside) and the cabin size derived from the cockpit block's own dimensions -
        // radius of a sphere of the cabin's volume, and the nearest / farthest wall distances from its centre.
        internal static float TryGetCockpitCabin(RealisticSoundPlusSettings settings, out float radius, out float near, out float far)
        {
            ResolveCockpitCabinAir(settings);
            radius = _cockpitCabinRadius;
            near = _cockpitCabinNear;
            far = _cockpitCabinFar;
            return _cockpitCabin;
        }

        internal static float ResolveCockpitCabinAir(RealisticSoundPlusSettings settings)
        {
            float scale = settings != null ? Clamp01(settings.PlayerFilterCockpitCabinAir) : 0f;
            DateTime now = DateTime.UtcNow;
            if (now - _cockpitProbeUtc > TimeSpan.FromMilliseconds(100))
            {
                _cockpitProbeUtc = now;
                bool enclosed = false;
                try
                {
                    V2AudioListenerState listener = AudioEngineV2Runtime.Listener;
                    if (listener.SeatedInShip && listener.InsideShip
                        && MySession.Static?.LocalCharacter?.Parent is MyCockpit cockpit)
                    {
                        enclosed = cockpit.BlockDefinition != null && cockpit.BlockDefinition.IsPressurized;
                        if (enclosed && cockpit.CubeGrid != null)
                        {
                            Vector3I cells = cockpit.BlockDefinition.Size;
                            float cell = cockpit.CubeGrid.GridSize * CockpitInteriorScale;
                            float x = Math.Max(1, cells.X) * cell, y = Math.Max(1, cells.Y) * cell, z = Math.Max(1, cells.Z) * cell;
                            _cockpitCabinRadius = Clamp((float)Math.Pow(3.0 * x * y * z / (4.0 * Math.PI), 1.0 / 3.0), 0.6f, 4f);
                            _cockpitCabinNear = Clamp(Math.Min(x, Math.Min(y, z)) * 0.5f, 0.35f, 3f);
                            _cockpitCabinFar = Clamp(Math.Max(x, Math.Max(y, z)) * 0.5f, _cockpitCabinNear, 6f);
                        }
                    }
                }
                catch
                {
                    enclosed = false;
                }

                _cockpitEnclosed = enclosed;
            }

            float seconds = (float)Math.Max(0.0, Math.Min(0.5, (now - _cockpitCabinUtc).TotalSeconds));
            _cockpitCabinUtc = now;
            float step = CockpitCabinSlewPerSecond * seconds;
            float target = _cockpitEnclosed ? 1f : 0f;
            _cockpitCabin = target > _cockpitCabin ? Math.Min(target, _cockpitCabin + step) : Math.Max(target, _cockpitCabin - step);
            return _cockpitCabin * scale;
        }

        // playerOwnSound: true for the player's own sounds (menu/HUD, suit, movement) - those get the enclosed-cockpit
        // rule. False for an action cue whose emitter could not be resolved (e.g. a ship drill for a frame or two):
        // it is not known to be inside the cockpit, so it must not be un-muffled by it.
        private static bool TryCalculatePlayerLocal(IMySourceVoice voice, string cueName, float score, RealisticSoundPlusSettings settings, bool playerOwnSound, out V2PlayerFilterSample sample)
        {
            sample = default(V2PlayerFilterSample);
            float localAtmosphere = 1f;
            if (V2PlayerEnvironmentTelemetry.TryGetLatest(out V2PlayerEnvironmentSample env))
                localAtmosphere = env.LocalAtmosphere;

            localAtmosphere = GetEffectiveAtmosphere(localAtmosphere, settings);
            if (playerOwnSound)
                localAtmosphere = Math.Max(localAtmosphere, ResolveCockpitCabinAir(settings));
            // Breathing, choking, the visor's own clunk: heard inside the helmet / your own head, not through the room's
            // air. They were following the room down to 115 Hz as it vented (Pete's log, 2026-12-02).
            if (playerOwnSound && IsInsideHelmetCue(voice))
            {
                _dDetail = "inside-helmet";
                return false;
            }

            float muffle = Clamp01(1f - localAtmosphere);
            float frequency = V2AirPressure.ToneCutoff(localAtmosphere, settings.Filter2Frequency, settings);

            // A governed character / tool emitter no longer gets the game's helmet effect (whose on/off restarted
            // the sound); the closed visor's dulling is applied here instead, as for block sounds.
            if (_helmetBlend > 0.001f
                && settings.PlayerFilterHelmetCutoff < settings.Filter2Frequency
                && IsHelmetDulledGovernedVoice(voice))
            {
                float withHelmet = V2AirPressure.SeriesCutoff(frequency, settings.PlayerFilterHelmetCutoff, settings.Filter2Frequency);
                frequency = BlendCutoff(frequency, withHelmet, _helmetBlend);
                if (muffle <= FilterBypassMuffle)
                    muffle = FilterBypassMuffle + 0.01f;
            }

            if (muffle <= FilterBypassMuffle)
                return false;

            sample = new V2PlayerFilterSample
            {
                Category = "local",
                CueName = cueName,
                Score = score,
                Distance = 0f,
                Muffle = muffle,
                // The player's own sounds have no wall in the way: level and tone are the shared pressure curve.
                Frequency = frequency,
                Q = settings.Filter2Q,
                LocalAtmosphere = localAtmosphere,
                OpenFraction = 1f,
                VolumeGain = V2AirPressure.Level(localAtmosphere, settings)
            };
            return true;
        }

        private static bool ApplyVolumeIfNeeded(IMySourceVoice voice, ref V2PlayerFilterSample sample)
        {
            if (voice == null || !voice.IsValid)
                return false;

            bool controlsVolume = string.Equals(sample.Category, "block", StringComparison.OrdinalIgnoreCase)
                || string.Equals(sample.Category, "env", StringComparison.OrdinalIgnoreCase)
                || string.Equals(sample.Category, "local", StringComparison.OrdinalIgnoreCase);
            if (!controlsVolume)
            {
                RestoreVoiceVolumeIfTracked(voice);
                return false;
            }

            bool environment = string.Equals(sample.Category, "env", StringComparison.OrdinalIgnoreCase);
            float gainLimit = string.Equals(sample.Category, "block", StringComparison.OrdinalIgnoreCase) ? 6f : 1f;
            float gain = Clamp(sample.VolumeGain <= 0f ? 0f : sample.VolumeGain, 0f, gainLimit);
            // A voice that has just been bound to its sound starts AT its target level. Smoothing it down from the
            // game's starting multiplier (1) let every restarted block sound play at full volume and take 4-5 s to
            // sink back to its muffled level.
            bool newlyBound = ConsumeVoiceBound(voice);
            if (newlyBound)
            {
                BaseVoiceMultipliers.Remove(voice);
                VolumeSmoothingStates.Remove(voice);
                LastVoiceVolumeSignatures.Remove(voice);
            }

            VoiceGainBox gainBox = VoiceGains.GetOrCreateValue(voice);
            float gameBase = gainBox.GameBase;
            if (gameBase >= 0f)
                BaseVoiceMultipliers[voice] = gameBase;   // the game keeps writing its own multiplier: that is the base
            if (!BaseVoiceMultipliers.TryGetValue(voice, out float baseMultiplier))
            {
                baseMultiplier = voice.VolumeMultiplier;
                BaseVoiceMultipliers[voice] = baseMultiplier;
            }

            float controlBase = baseMultiplier;
            if (environment && controlBase <= 0.001f)
                controlBase = 1f;

            float target = controlBase * gain;
            float observedVolume = voice.Volume;
            if (environment && observedVolume <= 0.001f && target > 0.001f)
            {
                if (TryForceEnvironmentCarrierVolume(voice, 1f, out observedVolume))
                    sample.EnvironmentCarrierForced = true;
                else
                    sample.EnvironmentCarrierUnavailable = true;
            }

            sample.BaseVoiceMultiplier = baseMultiplier;
            sample.TargetMultiplier = target;
            sample.VoiceVolume = observedVolume;
            sample.RequestedOutput = observedVolume * target;
            sample.EffectiveOutput = observedVolume * voice.VolumeMultiplier;
            float smoothedTarget = SmoothVolumeMultiplier(voice, target, sample.Category, newlyBound);
            gainBox.Gain = controlBase > 0.001f ? smoothedTarget / controlBase : gain;
            // Field comparison instead of a per-call string.Format signature (same 1/1000 quantization). Same dedup,
            // no allocation; the explicit VolumeMultiplier delta check below still guards the actual skip.
            string normalizedCategory = sample.Category ?? "?";
            int targetMilli = (int)Math.Round(smoothedTarget * 1000f);
            int baseMilli = (int)Math.Round(controlBase * 1000f);
            if (LastVoiceVolumeSignatures.TryGetValue(voice, out VoiceVolumeSig previous)
                && previous.TargetMilli == targetMilli
                && previous.BaseMilli == baseMilli
                && string.Equals(previous.Category, normalizedCategory, StringComparison.Ordinal)
                && Math.Abs(voice.VolumeMultiplier - smoothedTarget) <= 0.002f)
            {
                sample.EffectiveOutput = observedVolume * voice.VolumeMultiplier;
                return true;
            }

            voice.VolumeMultiplier = smoothedTarget;
            sample.VoiceMultiplier = voice.VolumeMultiplier;
            sample.EffectiveOutput = observedVolume * voice.VolumeMultiplier;
            LastVoiceVolumeSignatures[voice] = new VoiceVolumeSig { Category = normalizedCategory, TargetMilli = targetMilli, BaseMilli = baseMilli };
            return true;
        }

        private static void RestoreVoiceVolumeIfTracked(IMySourceVoice voice)
        {
            if (voice == null)
                return;

            FilterSmoothingStates.Remove(voice);
            VolumeSmoothingStates.Remove(voice);

            if (VoiceGains.TryGetValue(voice, out VoiceGainBox gainBox))
            {
                // The game's base only means something while the mod was holding a gain on top of it. Voices are
                // pooled: a voice that last carried a character sound (game base 1) and now carries a thruster layer
                // kept that base, and this ran on it every pass - writing x1 over the layer's own level (x0.01-x0.45)
                // until the layer's next write a frame later. That was the idle-engine clicking of 2026-12-03.
                bool wasControlling = gainBox.Gain >= 0f;
                gainBox.Gain = -1f;   // released: the game's own writes pass straight through again
                if (wasControlling && gainBox.GameBase >= 0f)
                    BaseVoiceMultipliers[voice] = gainBox.GameBase;
                gainBox.GameBase = -1f;
            }

            if (BaseVoiceMultipliers.TryGetValue(voice, out float baseMultiplier) && voice.IsValid)
                voice.VolumeMultiplier = baseMultiplier;

            if (BaseVoiceRawVolumes.TryGetValue(voice, out float rawVolume) && voice.IsValid && rawVolume > 0.001f)
                TrySetRawVoiceVolume(voice, rawVolume, false);

            BaseVoiceMultipliers.Remove(voice);
            BaseVoiceRawVolumes.Remove(voice);
            LastVoiceVolumeSignatures.Remove(voice);
        }

        private static bool TryForceEnvironmentCarrierVolume(IMySourceVoice voice, float targetVolume, out float observedVolume)
        {
            observedVolume = voice?.Volume ?? 0f;
            if (voice == null || !voice.IsValid)
                return false;

            if (observedVolume > 0.001f)
                return true;

            if (!BaseVoiceRawVolumes.ContainsKey(voice))
                BaseVoiceRawVolumes[voice] = observedVolume;

            if (!TrySetRawVoiceVolume(voice, targetVolume, true))
            {
                BaseVoiceRawVolumes.Remove(voice);
                return false;
            }

            observedVolume = voice.Volume;
            if (observedVolume > 0.001f)
                return true;

            Type type = voice.GetType();
            RawVoiceVolumeMembers.TryGetValue(type, out MemberInfo member);
            RejectRawVoiceVolumeMember(type, member, "readback-zero");
            if (RawVoiceVolumeVerifyFailureLogs.Add(type))
            {
                V2DebugLog.WriteEvent(
                    "env-carrier-verify-failed",
                    type.FullName + " target=" + targetVolume.ToString("0.000", CultureInfo.InvariantCulture)
                    + " readback=" + observedVolume.ToString("0.000", CultureInfo.InvariantCulture)
                    + " candidates=" + DescribeVolumeCandidates(type));
            }

            BaseVoiceRawVolumes.Remove(voice);
            return false;
        }

        private static bool TrySetRawVoiceVolume(IMySourceVoice voice, float value, bool logDiagnostics)
        {
            if (voice == null)
                return false;

            Type type = voice.GetType();
            MemberInfo member = ResolveRawVoiceVolumeMember(type, logDiagnostics);
            if (member == null)
                return false;

            try
            {
                if (member is PropertyInfo property)
                    property.SetValue(voice, ConvertRawVolumeValue(value, property.PropertyType), null);
                else if (member is FieldInfo field)
                    field.SetValue(voice, ConvertRawVolumeValue(value, field.FieldType));
                else
                    return false;

                return true;
            }
            catch (Exception ex)
            {
                RejectRawVoiceVolumeMember(type, member, "write-failed");
                if (logDiagnostics && RawVoiceVolumeWriteFailureLogs.Add(type))
                    V2DebugLog.WriteEvent("env-carrier-write-failed", type.FullName + "." + member.Name + " " + ex.GetType().Name + ": " + ex.Message);

                return false;
            }
        }

        private static object ConvertRawVolumeValue(float value, Type targetType)
        {
            if (targetType == typeof(double))
                return (double)value;

            return value;
        }

        private static MemberInfo ResolveRawVoiceVolumeMember(Type type, bool logDiagnostics)
        {
            if (type == null)
                return null;

            if (RawVoiceVolumeMembers.TryGetValue(type, out MemberInfo cached))
                return cached;

            if (RawVoiceVolumeMemberMisses.Contains(type))
                return null;

            List<MemberInfo> candidates = new List<MemberInfo>();
            AddCandidate(candidates, FindWritableVolumeProperty(type));
            AddCandidate(candidates, FindVolumeField(type, "Volume"));
            AddCandidate(candidates, FindVolumeField(type, "m_volume"));
            AddCandidate(candidates, FindVolumeField(type, "volume"));
            AddCandidate(candidates, FindVolumeField(type, "<Volume>k__BackingField"));
            AddCandidate(candidates, FindFallbackVolumeField(type));

            MemberInfo member = null;
            for (int i = 0; i < candidates.Count; i++)
            {
                if (IsRejectedRawVoiceVolumeMember(type, candidates[i]))
                    continue;

                member = candidates[i];
                break;
            }

            if (member == null)
            {
                RawVoiceVolumeMemberMisses.Add(type);
                if (logDiagnostics)
                    V2DebugLog.WriteEvent("env-carrier-unavailable", "No writable raw Volume member on " + type.FullName + " candidates=" + DescribeVolumeCandidates(type));
                return null;
            }

            RawVoiceVolumeMembers[type] = member;
            if (logDiagnostics && RawVoiceVolumeMemberLogs.Add(type))
                V2DebugLog.WriteEvent("env-carrier-member", type.FullName + "." + member.Name);

            return member;
        }

        private static void AddCandidate(List<MemberInfo> candidates, MemberInfo member)
        {
            if (member == null)
                return;

            string key = BuildMemberKey(member);
            for (int i = 0; i < candidates.Count; i++)
            {
                if (string.Equals(BuildMemberKey(candidates[i]), key, StringComparison.Ordinal))
                    return;
            }

            candidates.Add(member);
        }

        private static bool IsRejectedRawVoiceVolumeMember(Type type, MemberInfo member)
        {
            if (type == null || member == null)
                return false;

            return RejectedRawVoiceVolumeMembers.TryGetValue(type, out HashSet<string> rejected)
                && rejected.Contains(BuildMemberKey(member));
        }

        private static void RejectRawVoiceVolumeMember(Type type, MemberInfo member, string reason)
        {
            if (type == null || member == null)
                return;

            if (!RejectedRawVoiceVolumeMembers.TryGetValue(type, out HashSet<string> rejected))
            {
                rejected = new HashSet<string>(StringComparer.Ordinal);
                RejectedRawVoiceVolumeMembers[type] = rejected;
            }

            string key = BuildMemberKey(member);
            if (rejected.Add(key))
                V2DebugLog.WriteEvent("env-carrier-member-rejected", type.FullName + "." + member.Name + " reason=" + reason);

            RawVoiceVolumeMembers.Remove(type);
            RawVoiceVolumeMemberMisses.Remove(type);
        }

        private static string BuildMemberKey(MemberInfo member)
        {
            return member == null ? "?" : member.MemberType + ":" + member.Name;
        }

        private static PropertyInfo FindWritableVolumeProperty(Type type)
        {
            PropertyInfo property = type.GetProperty("Volume", InstanceMembers);
            if (property == null || property.GetSetMethod(true) == null || !IsSupportedRawVolumeType(property.PropertyType))
                return null;

            return property;
        }

        private static FieldInfo FindVolumeField(Type type, string name)
        {
            FieldInfo field = type.GetField(name, InstanceMembers);
            if (field == null || !IsSupportedRawVolumeType(field.FieldType))
                return null;

            return field;
        }

        private static FieldInfo FindFallbackVolumeField(Type type)
        {
            FieldInfo[] fields = type.GetFields(InstanceMembers);
            for (int i = 0; i < fields.Length; i++)
            {
                FieldInfo field = fields[i];
                string name = field.Name ?? string.Empty;
                if (!IsSupportedRawVolumeType(field.FieldType))
                    continue;

                if (name.IndexOf("volume", StringComparison.OrdinalIgnoreCase) < 0)
                    continue;

                if (name.IndexOf("multiplier", StringComparison.OrdinalIgnoreCase) >= 0
                    || name.IndexOf("curve", StringComparison.OrdinalIgnoreCase) >= 0
                    || name.IndexOf("fade", StringComparison.OrdinalIgnoreCase) >= 0)
                    continue;

                return field;
            }

            return null;
        }

        private static bool IsSupportedRawVolumeType(Type type)
        {
            return type == typeof(float) || type == typeof(double);
        }

        private static string DescribeVolumeCandidates(Type type)
        {
            StringBuilder builder = new StringBuilder();
            FieldInfo[] fields = type.GetFields(InstanceMembers);
            for (int i = 0; i < fields.Length; i++)
            {
                FieldInfo field = fields[i];
                if (field.Name.IndexOf("volume", StringComparison.OrdinalIgnoreCase) < 0)
                    continue;

                if (builder.Length > 0)
                    builder.Append(',');

                builder.Append("field:");
                builder.Append(field.Name);
                builder.Append('/');
                builder.Append(field.FieldType.Name);
            }

            PropertyInfo[] properties = type.GetProperties(InstanceMembers);
            for (int i = 0; i < properties.Length; i++)
            {
                PropertyInfo property = properties[i];
                if (property.Name.IndexOf("volume", StringComparison.OrdinalIgnoreCase) < 0)
                    continue;

                if (builder.Length > 0)
                    builder.Append(',');

                builder.Append("prop:");
                builder.Append(property.Name);
                builder.Append('/');
                builder.Append(property.PropertyType.Name);
                builder.Append(property.GetSetMethod(true) != null ? "/set" : "/get");
            }

            return builder.Length == 0 ? "none" : builder.ToString();
        }

        // Pre-apply the per-voice block/aux muffle to a freshly-bound voice BEFORE its first audio frame. ProcessVoices
        // runs at most every 50ms and only sees a voice once it IsPlaying, so a cold block voice (a door opening, a
        // cockpit cue) plays UNFILTERED for up to a frame or two - a bright full-volume burst that is the "first time
        // this sound plays" pop. Running the SAME classify+apply once at bind time closes that window with the SAME
        // occlusion-driven target (no per-block special-casing). Only applies when the target is actually muffled; an
        // unmuffled voice is correct unfiltered, so it is left alone. The 50ms ProcessVoices pass still refines it.
        public static bool TryPreFilterNewVoice(IMySourceVoice voice, RealisticSoundPlusSettings settings)
        {
            if (voice == null || settings == null || !settings.PlayerFilterEnabled || !voice.IsValid)
                return false;

            string cueName = voice.CueEnum.ToString();
            if (string.IsNullOrWhiteSpace(cueName) || cueName == "NullOrEmpty")
                return false;

            // Volume isn't established at bind, so pass a nominal score: classification only needs the cue + physical
            // source to derive the cutoff target. We apply ONLY the filter here, never the volume.
            // CACHE-ONLY: the occlusion must NOT run a fresh synchronous probe/flood here - that ran on the game thread
            // for every block-sound start and stalled the frame for re-triggering machine cues (the continuous hitch).
            // We reuse the source's already-computed occlusion (a re-trigger hits its prior probe); a first-ever play
            // finds no cache, classifies as unoccluded, and is skipped - the reactive 50ms pass filters it shortly.
            V2PlayerFilterSample sample;
            V2AuxSourceOcclusionTelemetry.BeginCacheOnlyProbe();
            bool classified;
            try
            {
                classified = TryClassifyAndCalculate(voice, cueName, 1f, settings, out sample);
            }
            finally
            {
                V2AuxSourceOcclusionTelemetry.EndCacheOnlyProbe();
            }
            if (!classified)
                return false;

            if (sample.Muffle <= FilterBypassMuffle)
                return false;

            return ApplyFilterIfChanged(voice, settings.Filter2Type, sample.Frequency, sample.Q, sample.Category);
        }

        private static bool ApplyFilterIfChanged(IMySourceVoice voice, string filterType, float frequency, float q, string category)
        {
            if (voice == null || !voice.IsValid)
                return false;

            SmoothFilterParameters(voice, filterType, frequency, q, category, out float smoothedFrequency, out float smoothedQ);

            // Field comparison instead of a per-call string.Format signature (same quantization: freq to whole Hz, Q
            // to 1/100). Skips the redundant biquad write when nothing changed; getting the rounding marginally
            // different only changes the skip rate, never the value actually written below - so it is output-safe.
            string normalizedCategory = category ?? "?";
            string normalizedType = filterType ?? "LowPass";
            int freqHz = (int)Math.Round(RspDynamicAudioFilters.SanitizeFrequency(smoothedFrequency));
            int qCenti = (int)Math.Round(RspDynamicAudioFilters.SanitizeQ(smoothedQ) * 100f);

            if (LastVoiceSignatures.TryGetValue(voice, out VoiceFilterSig previous)
                && previous.FreqHz == freqHz
                && previous.QCenti == qCenti
                && string.Equals(previous.Category, normalizedCategory, StringComparison.Ordinal)
                && string.Equals(previous.FilterType, normalizedType, StringComparison.Ordinal))
                return true;

            bool applied = RspDynamicAudioFilters.TryApplyLiveFilterParameters(voice, filterType, smoothedFrequency, smoothedQ);
            if (applied)
                LastVoiceSignatures[voice] = new VoiceFilterSig { Category = normalizedCategory, FilterType = normalizedType, FreqHz = freqHz, QCenti = qCenti };

            return applied;
        }

        private static void SmoothFilterParameters(IMySourceVoice voice, string filterType, float targetFrequency, float targetQ, string category, out float smoothedFrequency, out float smoothedQ)
        {
            DateTime now = DateTime.UtcNow;
            targetFrequency = RspDynamicAudioFilters.SanitizeFrequency(targetFrequency);
            targetQ = RspDynamicAudioFilters.SanitizeQ(targetQ);
            string normalizedType = filterType ?? "LowPass";
            string normalizedCategory = category ?? "?";

            if (!FilterSmoothingStates.TryGetValue(voice, out AuxFilterSmoothingState state)
                || !string.Equals(state.FilterType, normalizedType, StringComparison.OrdinalIgnoreCase)
                || !string.Equals(state.Category, normalizedCategory, StringComparison.OrdinalIgnoreCase)
                || now - state.UpdatedUtc > SampleLifetime)
            {
                state = new AuxFilterSmoothingState
                {
                    FilterType = normalizedType,
                    Category = normalizedCategory,
                    Frequency = targetFrequency,
                    Q = targetQ,
                    UpdatedUtc = now
                };
                FilterSmoothingStates[voice] = state;
                smoothedFrequency = targetFrequency;
                smoothedQ = targetQ;
                return;
            }

            double elapsedSeconds = Math.Max(0.0, (now - state.UpdatedUtc).TotalSeconds);
            float smoothingMs = ResolveVoiceSmoothingMs();
            float alpha = smoothingMs <= 0.001f
                ? 1f
                : (float)Math.Max(0.0, Math.Min(1.0, elapsedSeconds / (smoothingMs / 1000.0)));

            float currentLog = (float)Math.Log(Math.Max(1f, state.Frequency));
            float targetLog = (float)Math.Log(Math.Max(1f, targetFrequency));
            smoothedFrequency = RspDynamicAudioFilters.SanitizeFrequency((float)Math.Exp(currentLog + (targetLog - currentLog) * alpha));
            smoothedQ = RspDynamicAudioFilters.SanitizeQ(state.Q + (targetQ - state.Q) * alpha);

            state.Frequency = smoothedFrequency;
            state.Q = smoothedQ;
            state.UpdatedUtc = now;
            FilterSmoothingStates[voice] = state;
        }

        private static void ClearVoiceFilterIfTracked(IMySourceVoice voice, RealisticSoundPlusSettings settings)
        {
            if (voice == null)
                return;

            FilterSmoothingStates.Remove(voice);
            if (!LastVoiceSignatures.ContainsKey(voice))
                return;

            if (voice.IsValid)
                RspDynamicAudioFilters.TryApplyLiveFilterParameters(voice, "LowPass", RspDynamicAudioFilters.MaxFilterFrequency, settings.Filter2Q);

            LastVoiceSignatures.Remove(voice);
        }

        private static void ClearVoiceControlsIfTracked(IMySourceVoice voice, RealisticSoundPlusSettings settings)
        {
            ClearVoiceFilterIfTracked(voice, settings);
            RestoreVoiceVolumeIfTracked(voice);
        }

        private static void ClearTrackedVoices()
        {
            HashSet<IMySourceVoice> voices = new HashSet<IMySourceVoice>(LastVoiceSignatures.Keys);
            foreach (IMySourceVoice voice in BaseVoiceMultipliers.Keys)
                voices.Add(voice);
            foreach (IMySourceVoice voice in FilterSmoothingStates.Keys)
                voices.Add(voice);
            foreach (IMySourceVoice voice in VolumeSmoothingStates.Keys)
                voices.Add(voice);

            List<IMySourceVoice> snapshot = new List<IMySourceVoice>(voices);
            for (int i = 0; i < snapshot.Count; i++)
            {
                IMySourceVoice voice = snapshot[i];
                if (voice != null && voice.IsValid)
                {
                    RspDynamicAudioFilters.TryApplyLiveFilterParameters(voice, "LowPass", RspDynamicAudioFilters.MaxFilterFrequency, SettingsManager.Current.Filter2Q);
                    RestoreVoiceVolumeIfTracked(voice);
                }
            }

            LastVoiceSignatures.Clear();
            BaseVoiceMultipliers.Clear();
            BaseVoiceRawVolumes.Clear();
            LastVoiceVolumeSignatures.Clear();
            FilterSmoothingStates.Clear();
            VolumeSmoothingStates.Clear();
            Samples.Clear();
        }

        // Which emitters does the mod govern outright: one recording (always the arcade one) and no game filter
        // effect? Any emitter whose sound this runtime itself filters for air pressure - a block's own sound, the
        // player's character (jetpack, footsteps, jump, helmet), a hand tool or other world emitter - but never a
        // thruster / engine layer (the engine runtime owns those) or UI. The game otherwise swaps the "Real" and "Arc"
        // recordings, and its filter effect, on its own void / air / visor test and restarts the sound each time:
        // the jetpack jumped from RealPlayJetRun (base volume 0.15) to ArcPlayJetRun (0.2) the instant Pete's room
        // stopped being "void" (2026-12-02), in the middle of the mod's smooth pressure ramp. The pair facts are
        // cached per sound pair - this is asked for every looping emitter on every update.
        private sealed class GovernedPair
        {
            public bool Usable;            // has an arcade recording, not an engine / UI cue, not a one-mode cue
            public bool BlockRule;         // the rule block emitters always used
            public bool ActionCue;
            public bool PlayerLocalCue;
            public bool EnvironmentCue;
            public bool HelmetModifiable;  // the game would dull it behind a closed visor
        }

        private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<MySoundPair, GovernedPair> GovernedPairs = new System.Runtime.CompilerServices.ConditionalWeakTable<MySoundPair, GovernedPair>();

        internal static bool GovernsEmitter(MyEntity3DSoundEmitter emitter, MySoundPair pair)
        {
            RealisticSoundPlusSettings settings = SettingsManager.Current;
            if (settings == null || !settings.PlayerFilterEnabled || !settings.PlayerFilterBlockUnifiedCue)
                return false;

            if (emitter == null || pair == null || AudioEngineV2Runtime.IsV2Emitter(emitter))
                return false;

            GovernedPair info = GovernedPairs.GetValue(pair, ClassifyPair);
            if (!info.Usable)
                return false;

            // Mirror TryClassifyAndCalculate: govern only what one of its enabled rules will actually filter.
            VRage.Game.Entity.MyEntity entity = emitter.Entity;
            if (entity is MyCubeBlock)
                return settings.PlayerFilterBlockEnabled && info.BlockRule;
            if (info.ActionCue && settings.PlayerFilterBlockEnabled)
                return true;
            if (info.PlayerLocalCue)
                return settings.PlayerFilterLocalEnabled;
            if (info.EnvironmentCue)
                return settings.PlayerFilterEnvironmentEnabled;
            if (entity is Sandbox.Game.Entities.Character.MyCharacter)
                return false;   // a character sound no rule claims stays the game's
            return settings.PlayerFilterBlockEnabled;   // any other physical emitter: the block path
        }

        // True when the voice is played by an emitter the mod governs AND its sound is one a closed visor dulls -
        // the game's helmet effect was removed from it, so the mod has to apply the helmet low-pass itself.
        private static bool IsHelmetDulledGovernedVoice(IMySourceVoice voice)
        {
            if (!RspDynamicAudioFilters.TryResolveEmitter(voice, out MyEntity3DSoundEmitter emitter) || emitter == null)
                return false;

            MySoundPair pair = emitter.SoundPair;
            return pair != null && GovernsEmitter(emitter, pair) && GovernedPairs.GetValue(pair, ClassifyPair).HelmetModifiable;
        }

        private static GovernedPair ClassifyPair(MySoundPair pair)
        {
            GovernedPair info = new GovernedPair();
            try
            {
                string cue = pair.Arcade.IsNull ? null : pair.Arcade.ToString();
                if (string.IsNullOrWhiteSpace(cue) || cue == "NullOrEmpty")
                    return info;

                VRage.Data.Audio.MySoundData arcadeData = MyAudio.Static?.GetCue(pair.Arcade);
                VRage.Data.Audio.MySoundData realisticData = pair.Realistic.IsNull ? null : MyAudio.Static?.GetCue(pair.Realistic);
                bool oneMode = realisticData != null && realisticData.AlwaysUseOneMode;   // the game never swaps it
                bool engine = V2AuxCueClassifier.IsEngineCue(cue) || EngineAudioClassifier.IsKnownEngineCue(cue);
                bool ui = V2AuxCueClassifier.IsNonWorldCue(cue) && !V2AuxCueClassifier.IsImmersiveUiCue(cue);

                info.ActionCue = V2AuxCueClassifier.IsControllableActionCue(cue);
                info.PlayerLocalCue = V2AuxCueClassifier.IsPlayerLocalCue(cue);
                info.EnvironmentCue = V2AuxCueClassifier.IsEnvironmentCue(cue);
                info.HelmetModifiable = arcadeData == null || arcadeData.ModifiableByHelmetFilters;
                info.Usable = arcadeData != null && !oneMode && !engine && !ui;
                info.BlockRule = info.Usable
                    && !V2AuxCueClassifier.IsNonWorldCue(cue)
                    && (!info.PlayerLocalCue || info.ActionCue);
            }
            catch
            {
                info.Usable = false;
            }

            return info;
        }

        // Sounds the game plays INSIDE the helmet (breathing, visor open/close, choking): MySoundData marks them as
        // not dulled by helmet filters. Behind a closed visor they are carried by the suit's own air, not the room's.
        // Concurrent: the bind-time pre-filter can run the classifier on the sound thread.
        private static readonly System.Collections.Concurrent.ConcurrentDictionary<MyCueId, bool> InsideHelmetCues = new System.Collections.Concurrent.ConcurrentDictionary<MyCueId, bool>();

        private static bool IsInsideHelmetCue(IMySourceVoice voice)
        {
            try
            {
                MyCueId cue = voice.CueEnum;
                if (!InsideHelmetCues.TryGetValue(cue, out bool inside))
                {
                    VRage.Data.Audio.MySoundData data = MyAudio.Static?.GetCue(cue);
                    inside = data != null && !data.ModifiableByHelmetFilters;
                    InsideHelmetCues.TryAdd(cue, inside);
                }

                return inside;
            }
            catch
            {
                return false;
            }
        }

        // Helmet: 0 = open, 1 = closed, slewed so opening / closing the visor is a quick glide. The game's own
        // LowPassHelmet effect (1800 Hz) is no longer applied to governed block sounds; this replaces it.
        private static float _helmetBlend;
        private static DateTime _helmetBlendUtc = DateTime.MinValue;

        private static void UpdateHelmetBlend(DateTime now)
        {
            bool closed = false;
            try
            {
                var oxygen = MySession.Static?.LocalCharacter?.OxygenComponent;
                closed = oxygen != null && oxygen.HelmetEnabled;
            }
            catch
            {
            }

            float seconds = (float)Math.Max(0.0, Math.Min(0.5, (now - _helmetBlendUtc).TotalSeconds));
            _helmetBlendUtc = now;
            float step = 5f * seconds;
            float target = closed ? 1f : 0f;
            float helmetBefore = _helmetBlend;
            _helmetBlend = target > _helmetBlend ? Math.Min(target, _helmetBlend + step) : Math.Max(target, _helmetBlend - step);
            if (Math.Abs(_helmetBlend - helmetBefore) > 0.0005f)
                _helmetMovedUtc = now;
        }

        // Bind marks: set by the emitter-bind hook (possibly on the game's sound thread), consumed by the next pass.
        private sealed class VoiceBindMark
        {
            public long BoundTicks;
            public long ConsumedTicks;
        }

        private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<IMySourceVoice, VoiceBindMark> VoiceBindMarks = new System.Runtime.CompilerServices.ConditionalWeakTable<IMySourceVoice, VoiceBindMark>();

        internal static void MarkVoiceBound(IMySourceVoice voice)
        {
            if (voice == null)
                return;

            VoiceBindMarks.GetOrCreateValue(voice).BoundTicks = DateTime.UtcNow.Ticks;
            ReleaseVoiceLevelControl(voice);
        }

        // Voices are pooled: a new sound on this voice must not inherit the last one's level control. Also called for
        // voices this runtime never controls (the thruster layers), which is where the stale value did its damage.
        internal static void ReleaseVoiceLevelControl(IMySourceVoice voice)
        {
            if (voice != null && VoiceGains.TryGetValue(voice, out VoiceGainBox gainBox))
            {
                gainBox.Gain = -1f;
                gainBox.GameBase = -1f;
            }
        }

        private static bool ConsumeVoiceBound(IMySourceVoice voice)
        {
            if (!VoiceBindMarks.TryGetValue(voice, out VoiceBindMark mark) || mark.BoundTicks <= mark.ConsumedTicks)
                return false;

            long bound = mark.BoundTicks;
            mark.ConsumedTicks = bound;
            // Only a voice that really has just started: one first controlled long after its bind fades normally.
            return DateTime.UtcNow.Ticks - bound <= TimeSpan.FromMilliseconds(250).Ticks;
        }

        private static bool HasPendingBind(IMySourceVoice voice)
        {
            return VoiceBindMarks.TryGetValue(voice, out VoiceBindMark mark) && mark.BoundTicks > mark.ConsumedTicks;
        }

        // The game writes some emitters' VolumeMultiplier every frame - the character's movement / jetpack emitter is
        // set back to 1 on every PlayStateSound - straight through to the voice, wiping the mod's level until its next
        // 50 ms pass. In Pete's log of 2026-12-02 the jetpack in a near-vacuum room swung between x0.07 (mod) and x0.98
        // (game) several times a second. The game's value is the BASE; the mod's gain belongs on top of it. These
        // boxes carry the mod's current gain to the moment right after the game's write (see
        // CharacterSoundVolumePatch) and the game's latest base back to the next pass.
        private sealed class VoiceGainBox
        {
            public volatile float Gain = -1f;       // < 0: the mod is not controlling this voice's level
            public volatile float GameBase = -1f;   // < 0: the game has not rewritten it since the mod took over
        }

        private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<IMySourceVoice, VoiceGainBox> VoiceGains = new System.Runtime.CompilerServices.ConditionalWeakTable<IMySourceVoice, VoiceGainBox>();

        // Call right after the game has set emitter.VolumeMultiplier: keeps the mod's gain on top of the game's value.
        internal static void ReapplyGainAfterGameWrite(MyEntity3DSoundEmitter emitter)
        {
            IMySourceVoice voice = emitter?.Sound;
            if (voice == null || !voice.IsValid || !VoiceGains.TryGetValue(voice, out VoiceGainBox box))
                return;

            float gain = box.Gain;
            if (gain < 0f)
                return;

            float gameBase = emitter.VolumeMultiplier;
            box.GameBase = gameBase;
            float wanted = Clamp(gameBase * gain, 0f, 6f);
            if (Math.Abs(voice.VolumeMultiplier - wanted) > 0.0005f)
                voice.VolumeMultiplier = wanted;
        }

        // True for a voice this runtime was controlling as a block sound whose emitter can no longer be resolved.
        private static bool IsLosingBlockEmitter(IMySourceVoice voice)
        {
            return voice != null
                && !HasPendingBind(voice)
                && string.Equals(_dDetail ?? "no-emitter", "no-emitter", StringComparison.Ordinal)
                && !RspDynamicAudioFilters.TryResolveEmitter(voice, out _)
                && LastVoiceVolumeSignatures.TryGetValue(voice, out VoiceVolumeSig sig)
                && string.Equals(sig.Category, "block", StringComparison.Ordinal);
        }

        // How far the brighter path opens the cutoff: its level relative to the darker-but-louder path, on a decibel
        // scale. Equal or louder = fully open; 40 dB quieter = not at all. (A linear ratio shut the air path's highs
        // out almost completely while it was only a few dB under the hull path.)
        private static float PathShare(float level, float reference)
        {
            if (level <= 0.00001f)
                return 0f;
            if (level >= reference)
                return 1f;

            double db = 20.0 * Math.Log10(level / Math.Max(0.00001f, reference));
            return Clamp01((float)(1.0 + db / 40.0));
        }

        private static float SmoothVolumeMultiplier(IMySourceVoice voice, float target, string category, bool snap = false)
        {
            DateTime now = DateTime.UtcNow;
            target = Clamp(target, 0f, 6f);
            string normalizedCategory = category ?? "?";
            if (snap)
            {
                VolumeSmoothingStates[voice] = new AuxVolumeSmoothingState { Category = normalizedCategory, Multiplier = target, UpdatedUtc = now };
                return target;
            }

            if (!VolumeSmoothingStates.TryGetValue(voice, out AuxVolumeSmoothingState state)
                || !string.Equals(state.Category, normalizedCategory, StringComparison.OrdinalIgnoreCase)
                || now - state.UpdatedUtc > SampleLifetime)
            {
                state = new AuxVolumeSmoothingState
                {
                    Category = normalizedCategory,
                    Multiplier = voice != null && voice.IsValid ? Clamp(voice.VolumeMultiplier, 0f, 6f) : target,
                    UpdatedUtc = now
                };
                VolumeSmoothingStates[voice] = state;
            }

            double elapsedSeconds = Math.Max(0.0, (now - state.UpdatedUtc).TotalSeconds);
            float smoothingMs = ResolveVoiceSmoothingMs();
            float alpha = smoothingMs <= 0.001f
                ? 1f
                : (float)Math.Max(0.0, Math.Min(1.0, elapsedSeconds / (smoothingMs / 1000.0)));
            float smoothed = state.Multiplier + (target - state.Multiplier) * alpha;

            state.Multiplier = smoothed;
            state.UpdatedUtc = now;
            VolumeSmoothingStates[voice] = state;
            return smoothed;
        }

        private static void PurgeSamples()
        {
            DateTime now = DateTime.UtcNow;
            List<string> remove = null;
            foreach (KeyValuePair<string, V2PlayerFilterSample> pair in Samples)
            {
                if (now - pair.Value.UpdatedUtc <= SampleLifetime)
                    continue;

                if (remove == null)
                    remove = new List<string>();
                remove.Add(pair.Key);
            }

            if (remove == null)
                return;

            for (int i = 0; i < remove.Count; i++)
                Samples.Remove(remove[i]);
        }

        private static void LogIfDue()
        {
            if (!SettingsManager.Current.V2DebugLogEnabled)
                return;

            DateTime now = DateTime.UtcNow;
            if (now - _lastLogUtc < TimeSpan.FromSeconds(1))
                return;

            _lastLogUtc = now;
            V2DebugLog.WriteEvent("player-filter", FormatSummary()
                + " | nearblk: " + FormatNearestBlocks(6)
                + " | " + FormatSources(8).Replace(Environment.NewLine, "; "));
        }

        private static string BuildKey(V2PlayerFilterSample sample)
        {
            string key = (sample.Category ?? "?") + ":" + (sample.CueName ?? "?");

            // Block emitters are physical sources, so the same block cue can play from many positions at
            // once (e.g. the player's nearby base and a second base 60 km away). Keying by cue name alone
            // made them collide, and the last writer won — which is why the readout only ever showed the
            // distant base. Discriminate by the owning block's entity id (stable; a source 60 km out
            // jitters position by metres each frame, so a position key churns into hundreds of rows).
            // Fall back to a coarse position only when no entity id is available. Env/local stay
            // cue-keyed (they are listener-global).
            if (string.Equals(sample.Category, "block", StringComparison.OrdinalIgnoreCase))
            {
                if (sample.SourceEntityId != 0L)
                    key += "@e" + sample.SourceEntityId.ToString(CultureInfo.InvariantCulture);
                else if (sample.SourcePosition != Vector3D.Zero)
                    key += string.Format(
                        CultureInfo.InvariantCulture,
                        "@p{0:0}:{1:0}:{2:0}",
                        Math.Round(sample.SourcePosition.X / 4.0) * 4.0,
                        Math.Round(sample.SourcePosition.Y / 4.0) * 4.0,
                        Math.Round(sample.SourcePosition.Z / 4.0) * 4.0);
            }

            return key;
        }

        // Block sources sorted by the emitter's TRUE entity distance (not the source distance occlusion
        // uses, and not voice volume). This surfaces a block physically next to the listener even when
        // its SourcePosition is stale/far. Each row shows entDist (truth) vs srcDist (what occlusion
        // sees) vs srcVsEnt (how far SourcePosition has drifted from the real block). If srcVsEnt is
        // large while entDist is small, the source position is stale — the actual defect.
        public static string FormatNearestBlocks(int maxLines)
        {
            PurgeSamples();
            Vector3D listener = AudioEngineV2Runtime.Listener.Position;
            List<V2PlayerFilterSample> blocks = new List<V2PlayerFilterSample>();
            foreach (V2PlayerFilterSample sample in Samples.Values)
            {
                if (string.Equals(sample.Category, "block", StringComparison.OrdinalIgnoreCase))
                    blocks.Add(sample);
            }

            if (blocks.Count == 0)
                return "none";

            blocks.Sort((left, right) => EntityDistance(left, listener).CompareTo(EntityDistance(right, listener)));
            StringBuilder builder = new StringBuilder();
            int count = Math.Min(maxLines, blocks.Count);
            for (int i = 0; i < count; i++)
            {
                V2PlayerFilterSample sample = blocks[i];
                float divergence = (sample.SourcePosition != Vector3D.Zero && sample.EntityWorldPosition != Vector3D.Zero)
                    ? (float)Vector3D.Distance(sample.SourcePosition, sample.EntityWorldPosition)
                    : -1f;
                if (i > 0)
                    builder.Append("; ");

                builder.AppendFormat(
                    CultureInfo.InvariantCulture,
                    "{0} entDist={1:0}m srcDist={2:0}m srcVsEnt={3:0}m muff={4:0.00} open={5:0.00}",
                    Trim(sample.CueName, 20),
                    EntityDistance(sample, listener),
                    sample.Distance,
                    divergence,
                    sample.Muffle,
                    sample.OpenFraction);
            }

            return string.Format(CultureInfo.InvariantCulture, "count={0} {1}", blocks.Count, builder);
        }

        private static float EntityDistance(V2PlayerFilterSample sample, Vector3D listener)
        {
            if (sample.EntityWorldPosition == Vector3D.Zero || listener == Vector3D.Zero)
                return sample.Distance;

            return (float)Vector3D.Distance(sample.EntityWorldPosition, listener);
        }

        private static Vector3D TryGetEntityWorldPosition(MyEntity3DSoundEmitter emitter)
        {
            try
            {
                var entity = emitter?.Entity;
                if (entity == null)
                    return Vector3D.Zero;

                if (entity.PositionComp != null)
                    return entity.PositionComp.GetPosition();

                return entity.WorldMatrix.Translation;
            }
            catch
            {
                return Vector3D.Zero;
            }
        }

        internal static float GetEffectiveAtmosphere(float realAtmosphere, RealisticSoundPlusSettings settings)
        {
            // Manual override is used verbatim (it's a direct test value). The real atmosphere already arrives blended
            // (physical density + synthetic altitude ramp) from GetAtmosphericPressure, so the gradual entry/exit
            // easing is baked in - just clamp it here.
            if (settings != null && settings.PlayerFilterAtmosphereOverrideEnabled)
                return Clamp01(settings.PlayerFilterAtmosphereOverride);

            return Clamp01(realAtmosphere);
        }

        private static float CalculateEnvironmentGain(V2PlayerEnvironmentSample env, float localAtmosphere, float muffle, RealisticSoundPlusSettings settings, bool vanillaSuppressed)
        {
            // muffle = wall / structure muffle only; air pressure enters once, through the shared level curve.
            float pressure = V2AirPressure.Level(localAtmosphere, settings);
            float naturalAudibility = Clamp01(pressure * CalculateMuffleVolumeGain(muffle, settings?.PlayerFilterEnvironmentVolumeMuffleWeight ?? 1f));
            float floor = Clamp01((settings?.PlayerFilterEnvironmentMinGain ?? 0f) * pressure);
            return Math.Max(naturalAudibility, floor);
        }

        private static float CalculateMuffleVolumeGain(float muffle, float weight)
        {
            if (weight <= 0f)
                return 1f;

            float clear = 1f - Clamp01(muffle);
            return Clamp01((float)Math.Pow(clear, Math.Max(0.01f, weight)));
        }

        private static float Combine(float first, float second)
        {
            first = Clamp01(first);
            second = Clamp01(second);
            return Clamp01(first + (1f - first) * second);
        }

        private static float BlendCutoff(float clearCutoff, float muffledCutoff, float amount)
        {
            double logClear = Math.Log(Math.Max(1f, clearCutoff));
            double logMuffled = Math.Log(Math.Max(1f, muffledCutoff));
            return (float)Math.Exp(logClear + (logMuffled - logClear) * Clamp01(amount));
        }

        private static string Trim(string value, int max)
        {
            if (string.IsNullOrWhiteSpace(value))
                return "?";

            return value.Length <= max ? value : value.Substring(0, max - 3) + "...";
        }

        private static float Clamp01(float value)
        {
            if (value <= 0f)
                return 0f;

            return value >= 1f ? 1f : value;
        }

        private static float Clamp(float value, float min, float max)
        {
            if (value < min)
                return min;

            return value > max ? max : value;
        }

        private struct AuxFilterSmoothingState
        {
            public string FilterType;
            public string Category;
            public float Frequency;
            public float Q;
            public DateTime UpdatedUtc;
        }

        // Per-voice change-detection signatures, compared by field instead of a formatted string (no per-call alloc).
        private struct VoiceFilterSig
        {
            public string Category;
            public string FilterType;
            public int FreqHz;
            public int QCenti;
        }

        private struct VoiceVolumeSig
        {
            public string Category;
            public int TargetMilli;
            public int BaseMilli;
        }

        private struct AuxVolumeSmoothingState
        {
            public string Category;
            public float Multiplier;
            public DateTime UpdatedUtc;
        }

    }
}
