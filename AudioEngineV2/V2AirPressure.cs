using System;

namespace RealisticSoundPlus.AudioEngineV2
{
    // THE one place air pressure is turned into sound.
    //
    // Pipeline (everything downstream of the reading goes through here):
    //   game reading      exterior: MyPlanet.GetAirDensity; interior: the listener's room fill level
    //                     (V2PlayerEnvironmentTelemetry.ResolveLocalAtmosphere), cockpit rule on top for own sounds
    //   -> rate limit     MaxChangePerSecond: a full 0..1 swing takes at least Pressure Change Time, so an airlock
    //                     that the game fills in one tick still fades in; changes slower than that pass untouched
    //   -> shaping        Level()      how loud a sound carried by this air is          (0 in vacuum, 1 at full)
    //                     ToneCutoff() how bright it is: an even sweep in octaves from the tone floor up to clear
    //   -> consumers      block sounds, the player's own sounds, ambience, reverb, the engines' air leg
    //
    // Before this existed each consumer shaped pressure itself (2026-12-01 assessment): block sounds applied it to
    // volume twice (-21 dB at half pressure), own sounds once (-6 dB), reverb through a square root (-2.6 dB), and
    // the tone curves ran down to the 5 Hz WALL-muffle floor so half their travel was inaudible. Wall / structure
    // muffling is a separate thing and is combined with these two numbers by the consumer (multiply the levels,
    // SeriesCutoff the cutoffs) - never by feeding pressure back into the wall-muffle controls.
    internal static class V2AirPressure
    {
        public const float DefaultLevelCurve = 1f;
        public const float DefaultToneFloorHz = 80f;
        public const float DefaultChangeSeconds = 1.5f;

        // Level of an airborne sound at this pressure. Curve 1 = proportional to pressure (half pressure = -6 dB).
        public static float Level(float pressure, RealisticSoundPlusSettings settings)
        {
            pressure = Clamp01(pressure);
            if (pressure <= 0f)
                return 0f;
            if (pressure >= 1f)
                return 1f;

            float curve = settings != null ? settings.PressureLevelCurve : DefaultLevelCurve;
            if (curve < 0.05f)
                curve = 0.05f;
            return (float)Math.Pow(pressure, curve);
        }

        // Low-pass cutoff of an airborne sound at this pressure: clearHz at full pressure, the tone floor in vacuum,
        // a straight line in octaves between them.
        public static float ToneCutoff(float pressure, float clearHz, RealisticSoundPlusSettings settings)
        {
            pressure = Clamp01(pressure);
            float floorHz = settings != null ? settings.PressureToneFloor : DefaultToneFloorHz;
            floorHz = Math.Max(RspDynamicAudioFilters.MinFilterFrequency, floorHz);
            if (clearHz <= floorHz)
                return clearHz;

            double logFloor = Math.Log(floorHz);
            double logClear = Math.Log(clearHz);
            return (float)Math.Exp(logFloor + (logClear - logFloor) * pressure);
        }

        // Two low-passes in a row (e.g. thin air AND a wall), expressed against the clear cutoff: either one alone
        // gives its own cutoff, both clear gives clear, both active gives a little below the lower of the two.
        public static float SeriesCutoff(float firstHz, float secondHz, float clearHz)
        {
            clearHz = Math.Max(1f, clearHz);
            double lossA = Math.Max(1.0, clearHz / Math.Max(1f, firstHz));
            double lossB = Math.Max(1.0, clearHz / Math.Max(1f, secondHz));
            double loss = Math.Sqrt(lossA * lossA + lossB * lossB - 1.0);
            return (float)Math.Max(RspDynamicAudioFilters.MinFilterFrequency, clearHz / loss);
        }

        // Fastest the listener's pressure may change, in pressure units per second. 0 seconds = unlimited.
        public static float MaxChangePerSecond(RealisticSoundPlusSettings settings)
        {
            float seconds = settings != null ? settings.PressureChangeSeconds : DefaultChangeSeconds;
            return seconds <= 0.02f ? float.MaxValue : 1f / seconds;
        }

        private static float Clamp01(float value)
        {
            if (float.IsNaN(value) || value <= 0f)
                return 0f;
            return value >= 1f ? 1f : value;
        }
    }
}
