using System;
using VRageMath;

namespace RealisticSoundPlus.AudioEngineV2
{
    internal struct V2PlayerFilterSample
    {
        public DateTime UpdatedUtc;
        public string Category;
        public string CueName;
        public float Score;
        public Vector3D SourcePosition;
        public Vector3D EntityWorldPosition;
        public long SourceEntityId;
        public float Distance;
        public float Muffle;
        public float Frequency;
        public float Q;
        public float LocalAtmosphere;
        public float OpenFraction;
        public float VanillaMaxDistance;
        public float EffectiveRange;
        public float RangeScale;
        public bool CustomRangeApplied;
        public float VolumeGain;
        public float OcclusionMuffle;     // block/env: wall + structure muffle alone (pressure excluded)
        public float MuffleVolumeGain;    // block: air-path gain from walls and pressure (distance excluded)
        public float AirGain;        // block: gain of the air path alone
        public float HullGain;       // block: louder of the two structure-borne legs (0 = not coupled to the source grid)
        public float HullAirGain;    // block: hull -> the air around the listener -> ear (follows that air's pressure)
        public float ContactGain;    // block: hull -> body (seat / feet); the only leg left in vacuum
        public float HullCoupling;   // block: listener<->source-grid coupling used for HullGain
        public float VoiceVolume;
        public float VoiceMultiplier;
        public float BaseVoiceMultiplier;
        public float TargetMultiplier;
        public float EffectiveOutput;
        public float RequestedOutput;
        public bool EnvironmentCarrierForced;
        public bool EnvironmentCarrierUnavailable;
        public bool Applied;
    }
}
