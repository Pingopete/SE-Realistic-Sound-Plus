using System;
using RealisticSoundPlus.AudioEngineV2;
using Sandbox.Game.Entities;
using Sandbox.ModAPI;
using VRage.Utils;
using VRageMath;

namespace RealisticSoundPlus.Patches
{
    internal static class ExteriorSoundTransmission
    {
        private static readonly TimeSpan InsideShipReportLifetime = TimeSpan.FromMilliseconds(250);
        private static bool _pressureLookupDisabled;
        private static int _pressureLookupErrors;
        private static DateTime _lastInsideShipReportUtc = DateTime.MinValue;

        public static void ResetRuntimeState()
        {
            _pressureLookupDisabled = false;
            _pressureLookupErrors = 0;
            _lastInsideShipReportUtc = DateTime.MinValue;
        }

        public static void ReportListenerInsideShip(bool insideShip)
        {
            if (insideShip)
                _lastInsideShipReportUtc = DateTime.UtcNow;
        }

        public static float Calculate(Vector3D sourcePosition)
        {
            Vector3D listenerPosition = MyAPIGateway.Session?.Camera?.Position ?? Vector3D.Zero;
            if (listenerPosition == Vector3D.Zero)
                return 1f;

            return Calculate(listenerPosition, sourcePosition);
        }

        public static float Calculate(Vector3D listenerPosition, Vector3D sourcePosition)
        {
            var settings = SettingsManager.Current;
            float effectiveMuffling = CalculateEffectiveMufflingStrength(listenerPosition, sourcePosition, settings);
            if (effectiveMuffling <= 0f)
                return 1f;

            float distance = (float)Vector3D.Distance(listenerPosition, sourcePosition);
            float distanceGain = SixDirectionSourceModel.EvaluateDistanceGain(distance, settings.V2EmitterDistance, settings.V2DistanceCurve);
            float fullTransmission = Clamp01(Lerp(settings.InteriorBaseTransmission, 1f, distanceGain));
            return Clamp01(1f - (1f - fullTransmission) * effectiveMuffling);
        }

        public static float CalculateEffectiveMufflingStrength(Vector3D sourcePosition)
        {
            Vector3D listenerPosition = MyAPIGateway.Session?.Camera?.Position ?? Vector3D.Zero;
            if (listenerPosition == Vector3D.Zero)
                return SettingsManager.Current.MufflingStrength;

            return CalculateEffectiveMufflingStrength(listenerPosition, sourcePosition, SettingsManager.Current);
        }

        private static float CalculateEffectiveMufflingStrength(Vector3D listenerPosition, Vector3D sourcePosition, RealisticSoundPlusSettings settings)
        {
            float pressure = Math.Max(GetAtmosphericPressure(listenerPosition), GetAtmosphericPressure(sourcePosition));
            float atmosphericFloor = IsListenerInsideShip() ? settings.AtmosphericMufflingFloor : 0f;
            float pressureScale = Lerp(1f, atmosphericFloor, pressure);
            return Clamp01(settings.MufflingStrength * pressureScale);
        }

        private static bool IsListenerInsideShip()
        {
            if (AudioEngineV2Runtime.Listener.InsideShip)
                return true;

            if (DateTime.UtcNow - _lastInsideShipReportUtc <= InsideShipReportLifetime)
                return true;

            return false;
        }

        public static float GetAtmosphericPressure(Vector3D position)
        {
            if (SettingsManager.Current.V2AtmosphereOverrideEnabled)
                return Clamp01(SettingsManager.Current.V2AtmosphereOverride);

            if (_pressureLookupDisabled || position == Vector3D.Zero)
                return 0f;

            try
            {
                MyPlanet planet = MyGamePruningStructure.GetClosestPlanet(position);
                if (planet == null || !planet.HasAtmosphere)
                    return 0f;

                // This is the single atmosphere source every audio path reads. It is anchored to the GAME'S OWN air
                // density - the value that drives atmospheric thruster force, parachutes, wind turbines and the
                // character's atmosphere/void switch - so the muffle tracks what the game itself considers "air".
                return ComputePlanetPressure(planet, position, SettingsManager.Current.AtmosphereLeadIn, out _, out _);
            }
            catch (Exception ex)
            {
                if (++_pressureLookupErrors >= 3)
                {
                    _pressureLookupDisabled = true;
                    MyLog.Default.WriteLineAndConsole("[RealisticSoundPlus] Disabling atmospheric pressure lookup after error: " + ex);
                }

                return 0f;
            }
        }

        // Sound-ledger breakdown of GetAtmosphericPressure: the raw game values next to the number the mod derives
        // from them, so a disagreement between "what the game says the air is" and "what the mod muffles by" is visible.
        public struct AtmosphereDiagnosis
        {
            public bool HasPlanet;
            public string PlanetName;
            public bool HasAtmosphere;
            public float AirDensity;        // game: planet.GetAirDensity (0..1, physical)
            public float OxygenDensity;     // game: planet.GetOxygenForPosition
            public double Altitude;         // metres above the planet's average radius
            public float AtmosphereAltitude; // game: height of the atmosphere shell above the average radius
            public float BodyDensity;       // game: the body's atmosphere density setting (surface value)
            public float LeadIn;            // mod setting: 0 = exactly the game's density
            public float LeadInCurve;       // mod: the taller curve the lead-in blends toward
            public float Result;            // mod: AirDensity blended toward LeadInCurve by LeadIn, or the override
            public bool OverrideActive;
        }

        public static AtmosphereDiagnosis Diagnose(Vector3D position)
        {
            AtmosphereDiagnosis diag = new AtmosphereDiagnosis
            {
                OverrideActive = SettingsManager.Current.V2AtmosphereOverrideEnabled,
                Result = GetAtmosphericPressure(position)
            };

            if (position == Vector3D.Zero)
                return diag;

            try
            {
                MyPlanet planet = MyGamePruningStructure.GetClosestPlanet(position);
                if (planet == null)
                    return diag;

                diag.HasPlanet = true;
                diag.PlanetName = planet.Generator != null ? planet.Generator.Id.SubtypeName : planet.StorageName;
                diag.HasAtmosphere = planet.HasAtmosphere;
                diag.Altitude = (position - planet.PositionComp.GetPosition()).Length() - planet.AverageRadius;
                diag.AtmosphereAltitude = planet.AtmosphereAltitude;
                if (planet.HasAtmosphere)
                {
                    diag.OxygenDensity = planet.GetOxygenForPosition(position);
                    diag.BodyDensity = planet.Generator != null ? planet.Generator.Atmosphere.Density : 1f;
                    diag.LeadIn = SettingsManager.Current.AtmosphereLeadIn;
                    ComputePlanetPressure(planet, position, diag.LeadIn, out diag.AirDensity, out diag.LeadInCurve);
                }
            }
            catch
            {
            }

            return diag;
        }

        private static float Lerp(float from, float to, float amount)
        {
            return from + (to - from) * amount;
        }

        private static float Clamp01(float value)
        {
            if (value <= 0f)
                return 0f;

            return value >= 1f ? 1f : value;
        }

        // At lead-in 1 the fade spans this many times the body's REAL atmosphere height.
        private const float LeadInShellStretch = 3f;

        // Air pressure at a position near a planet, 0..1.
        //
        //   real   = planet.GetAirDensity: full at/below the body's average radius, falling in a straight line to 0 at
        //            the top of ITS atmosphere (AtmosphereAltitude = tallest terrain x LimitAltitude), times the body's
        //            density. Continuous - it has no step in it. Heights differ hugely per body: ~14.4 km on an
        //            Earth-like planet, ~1.1 km on Europa, where ordinary terrain height alone takes it from 1.0 to 0.5.
        //   leadIn = optional, default 0 (= exactly the game's value). Blends toward a TALLER copy of the same curve
        //            (LeadInShellStretch x the body's own shell height, eased so it lands on zero without a corner),
        //            for a more gradual approach from space. Scaled per body, so it stays proportionate on a small moon.
        //
        // History: this used to be max(real, fixed 25 km ramp that was 1.0 at the surface of every body). That ramp
        // overrode real density near any surface, so a thin/partial atmosphere read as full air and "air" extended far
        // past the real shell (Europa: mod 0.99 where the game had 0). It was added to cure a hard cutoff that was in
        // fact a binary pressure<=0.01 vacuum gate in the engine filter, removed in the same change.
        private static float ComputePlanetPressure(MyPlanet planet, Vector3D position, float leadIn, out float real, out float tall)
        {
            real = Clamp01(planet.GetAirDensity(position));
            tall = real;
            leadIn = Clamp01(leadIn);
            if (leadIn <= 0f)
                return real;

            float shell = planet.AtmosphereAltitude;
            if (shell <= 0f)
                return real;

            double altitude = (position - planet.PositionComp.GetPosition()).Length() - planet.AverageRadius;
            float bodyDensity = planet.Generator != null ? Clamp01(planet.Generator.Atmosphere.Density) : 1f;
            float t = Clamp01((float)(altitude / (shell * LeadInShellStretch))); // 0 at/below average radius .. 1 at the stretched top
            float eased = t * t * (3f - 2f * t); // smoothstep
            tall = Math.Max(real, bodyDensity * (1f - eased)); // never below the real value
            return Clamp01(real + (tall - real) * leadIn);
        }
    }
}
