using System;
using System.Linq;
using BepInEx.Configuration;
using HarmonyLib;
using UnityEngine;

namespace DFB.Fortress
{
    internal static class FortressRadar
    {
        private const string Section = "Fortress Radar";
        internal const float DefaultRangeKilometers = 600f;
        private const float DefaultMinimumSignalMultiplier = .40f;
        private const float DefaultScanHalfAngle = 180f;
        private const float DefaultScanInterval = .65f;
        private static readonly System.Reflection.FieldInfo ScanCone = AccessTools.Field(typeof(Radar), "radarCone");
        private static readonly System.Reflection.FieldInfo SearchInterval = AccessTools.Field(typeof(TargetDetector), "checkInterval");
        private static readonly System.Reflection.FieldInfo AlertInterval = AccessTools.Field(typeof(TargetDetector), "alertCheckInterval");
        private static ConfigEntry<float> rangeKm, threshold, halfAngle, interval;

        internal static void BindSettings(ConfigFile config)
        {
            rangeKm = config.Bind(Section, "RangeKilometers", DefaultRangeKilometers,
                new ConfigDescription("Native radar range coefficient in kilometers. Terrain, horizon, target radar return and jamming affect usable contact range.",
                    new AcceptableValueRange<float>(20f, 1000f)));
            threshold = config.Bind(Section, "MinimumSignalMultiplier", DefaultMinimumSignalMultiplier,
                new ConfigDescription("Fortress radar's native minimum signal relative to its donor. Lower values help detect small targets.",
                    new AcceptableValueRange<float>(.10f, 1f)));
            halfAngle = config.Bind(Section, "ScanHalfAngleDegrees", DefaultScanHalfAngle,
                new ConfigDescription("Native scan limit in degrees on either side of the radar's forward axis.",
                    new AcceptableValueRange<float>(30f, 180f)));
            interval = config.Bind(Section, "ScanIntervalSeconds", DefaultScanInterval,
                new ConfigDescription("Time between native search passes. A radar with contacts scans at 62 percent of this interval.",
                    new AcceptableValueRange<float>(.35f, 3f)));
        }

        internal static void Configure(Aircraft aircraft)
        {
            var radars = aircraft.GetComponentsInChildren<Radar>(true).Where(radar => radar.GetAttachedUnit() == aircraft &&
                radar.GetRadarRange() > 0f).ToArray();
            if (radars.Length == 0) throw new InvalidOperationException("Fortress's stock donor has no attached native radar to configure.");
            if (ScanCone?.FieldType != typeof(float) || SearchInterval?.FieldType != typeof(float) || AlertInterval?.FieldType != typeof(float))
                throw new MissingFieldException("Fortress native radar scan fields are unavailable.");

            float meters = (rangeKm?.Value ?? DefaultRangeKilometers) * 1000f;
            float minimumScale = threshold?.Value ?? DefaultMinimumSignalMultiplier;
            float cone = halfAngle?.Value ?? DefaultScanHalfAngle;
            float search = interval?.Value ?? DefaultScanInterval;
            float alert = search * .62f;
            foreach (var radar in radars)
            {
                RadarParams donor = radar.RadarParameters;
                float donorCone = (float)ScanCone.GetValue(radar);
                float donorSearch = (float)SearchInterval.GetValue(radar), donorAlert = (float)AlertInterval.GetValue(radar);
                var configured = donor;
                configured.maxRange = meters;
                configured.minSignal = Mathf.Max(.001f, donor.minSignal * minimumScale);
                radar.RadarParameters = configured;
                ScanCone.SetValue(radar, cone);
                SearchInterval.SetValue(radar, search);
                AlertInterval.SetValue(radar, alert);

                // Sample the same native signal function used for actual contacts. This is a clear-air
                // signal check only; the normal detector still performs terrain, horizon, and faction checks.
                float oldSmallSignal = donor.GetSignalStrength(Vector3.forward, meters, null, .01f, 0f, 0f);
                float smallSignal = radar.RadarParameters.GetSignalStrength(Vector3.forward, meters, null, .01f, 0f, 0f);
                Plugin.Log.LogInfo($"Fortress native radar {radar.name}: range_m={donor.maxRange:F0}->{radar.GetRadarRange():F0};" +
                    $"min_signal={donor.minSignal:F3}->{radar.GetMinSignal():F3};cone_half_deg={donorCone:F1}->{cone:F1};" +
                    $"search_s={donorSearch:F3}->{search:F3};track_scan_s={donorAlert:F3}->{alert:F3};" +
                    $"native_clear_signal_rcs_0.01_at_{meters:F0}m={oldSmallSignal:F3}->{smallSignal:F3};" +
                    $"clear_signal_pass={smallSignal >= radar.GetMinSignal()};terrain_horizon_iff=native.");
            }
        }

        internal static bool VerifyNativeParameters(Aircraft aircraft, out string evidence)
        {
            var donorPrefab = Encyclopedia.i.aircraft.FirstOrDefault(definition => definition?.jsonKey == "Darkreach")?.unitPrefab;
            var donorRadar = donorPrefab == null ? null : donorPrefab.GetComponentsInChildren<Radar>(true)
                .FirstOrDefault(radar => radar.GetRadarRange() > 0f);
            var native = aircraft != null ? aircraft.radar as Radar : null;
            if (donorRadar == null || native == null || native.GetAttachedUnit() != aircraft || native.GetScanPoint() == null)
            {
                evidence = "stock radar or native fixture scanner unavailable";
                return false;
            }

            var stock = donorRadar.RadarParameters;
            var current = native.RadarParameters;
            float search = (float)SearchInterval.GetValue(native), alert = (float)AlertInterval.GetValue(native);
            float cone = (float)ScanCone.GetValue(native);
            float expectedRange = 1000f * (rangeKm?.Value ?? DefaultRangeKilometers);
            float expectedMinimum = Mathf.Max(.001f, stock.minSignal * (threshold?.Value ?? DefaultMinimumSignalMultiplier));
            float expectedSearch = interval?.Value ?? DefaultScanInterval;
            float oldSignal = stock.GetSignalStrength(Vector3.forward, expectedRange, null, .01f, 0f, 0f);
            float newSignal = current.GetSignalStrength(Vector3.forward, expectedRange, null, .01f, 0f, 0f);
            bool passed = native.IsOperational() && Mathf.Approximately(native.GetRadarRange(), expectedRange) &&
                Mathf.Approximately(native.GetMinSignal(), expectedMinimum) &&
                Mathf.Approximately(cone, halfAngle?.Value ?? DefaultScanHalfAngle) && Mathf.Approximately(search, expectedSearch) &&
                Mathf.Approximately(alert, expectedSearch * .62f) && current.maxSignal == stock.maxSignal &&
                current.clutterFactor == stock.clutterFactor && current.dopplerFactor == stock.dopplerFactor && float.IsFinite(newSignal);
            evidence = $"range_m={native.GetRadarRange():F0};stock_range_m={donorRadar.GetRadarRange():F0};" +
                $"min_signal={native.GetMinSignal():F3};stock_min_signal={donorRadar.GetMinSignal():F3};" +
                $"half_cone_deg={cone:F2};stock_half_cone_deg={(float)ScanCone.GetValue(donorRadar):F2};" +
                $"search_seconds={search:F3};stock_search_seconds={(float)SearchInterval.GetValue(donorRadar):F3};" +
                $"contact_scan_seconds={alert:F3};stock_contact_scan_seconds={(float)AlertInterval.GetValue(donorRadar):F3};" +
                $"clear_air_sample_range_m={expectedRange:F0};clear_air_sample_game_rcs=.01;stock_clear_signal={oldSignal:F4};" +
                $"native_clear_signal={newSignal:F4};native_clear_signal_pass={newSignal >= expectedMinimum};scope=native_arithmetic_not_live_long_range_contact";
            return passed;
        }
    }
}
