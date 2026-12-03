using System;

namespace RealisticSoundPlus.AudioEngineV2
{
    internal struct V2PlayerEnvironmentSample
    {
        public DateTime UpdatedUtc;
        public bool Valid;
        public bool RaycastAvailable;
        public string RaycastMode;
        public float RayLength;
        public int RaysCast;
        public int OpenRays;
        public int BlockedRays;
        public float OpenRayWeight;
        public float TotalRayWeight;
        public float AverageBlockedMeters;
        public float WeightedBlockedMeters;
        public float VoxelBlockedMeters;
        public float OpenFraction;
        public float ApertureFraction;
        public float StructuralOcclusion;
        public float ContinuousMuffling;
        public bool VanillaInside;
        public bool SealedEstimate;
        public string SealedSource;
        public float SealedExtraMuffling;
        public float CabinSealedExtra;       // enclosed-cockpit share of the sealed term actually applied (0..factor)
        public float WindowBoostCoverage;    // fraction of the sky dome whose first barrier is a boosted window/panel
        public float ZenithRawVoxelMeters;   // diagnostic: rock along the straight-up sky ray, before the voxel weight
        public float ZenithRayDistance;      // diagnostic: that ray's first physics hit, -1 if none
        public long VoxelProbeErrors;        // diagnostic: voxel reads that threw since load
        public float FinalMuffling;
        public float WindExposure;
        public float WindAudibility;
        public float LocalAtmosphere;
        public bool PlanetEnvironmentAvailable;
        public float NaturalGravityStrength;
        public bool OxygenProbeAvailable;
        public bool OxygenRoomPresent;
        public bool OxygenRoomAirtight;
        public bool OxygenRoomDirty;
        public int OxygenRoomProbeCount;
        public int OxygenAirtightProbeCount;
        public float OxygenLevel;
        public float OxygenRoomLevel;
        public float OxygenRoomFillLevel;    // raw fill level of the listener's room (0 in an empty airlock)
        public float OxygenRoomEnvironment;  // raw EnvironmentOxygen of that room
        public string OxygenProbeSource;
        public long OxygenGridEntityId;
        public string RoomName;
        public string ListenerMode;
        public bool ReverbRoomAvailable;
        public string ReverbRoomSource;
        public int ReverbRoomRays;
        public int ReverbRoomHits;
        public int ReverbRoomOpenRays;
        public float ReverbRoomNearDistance;
        public float ReverbRoomMedianDistance;
        public float ReverbRoomP75Distance;
        public float ReverbRoomP90Distance;
        public float ReverbRoomMeanDistance;
        public float ReverbRoomClosedFraction;
        public float ReverbRoomEquivalentRadius;
        public float ReverbAutoRoomSize;
        public float ReverbAutoDiffusion;
        public float ReverbAutoDecaySeconds;
        public float ReverbAutoEarlyGainDb;
        public float ReverbAutoTailGainDb;
        public float ReverbAutoPredelayMs;
        public float ReverbAutoLateDelayMs;
        public float ReverbAutoDensity;
        public float ReverbAutoToneHz;
        public float ReverbAutoHighFrequencyDb;
    }
}
