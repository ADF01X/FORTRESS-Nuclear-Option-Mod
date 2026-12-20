using System;
using System.Linq;
using System.Collections.Generic;
using BepInEx.Configuration;
using HarmonyLib;
using UnityEngine;

namespace DFB.Fortress
{
    public sealed class FortressOpticalDetector : TargetDetector
    {
        internal void Configure(Aircraft aircraft, Transform aperture, UnitPart mountingPart,
            float range, float opticalMagnification)
        {
            attachedUnit = aircraft;
            scanner = aperture;
            part = mountingPart;
            visualRange = range;
            magnification = opticalMagnification;
            maxSpeed = float.MaxValue;
            rotators = Array.Empty<Rotator>();
        }

        protected override void TargetDetector_OnApplyDamage(UnitPart.OnApplyDamage damage)
        {
            if (damage.detached || damage.hitPoints <= 0f) DisableTargetDetector();
        }
    }

    internal static class FortressOptical
    {
        private const string Section = "Fortress Optical";
        private const float DefaultRangeKm = 200f, DefaultMagnification = 20f, DefaultSearchSeconds = 3f;
        private const float StockTargetClip = 60000f, CameraClipStep = 5000f;
        private static ConfigEntry<float> rangeKm, magnification, scanInterval;
        private static readonly System.Reflection.FieldInfo SearchInterval = AccessTools.Field(typeof(TargetDetector), "checkInterval");
        internal static float RangeMeters => 1000f * (rangeKm?.Value ?? DefaultRangeKm);

        internal static void Install(Harmony harmony, ConfigFile config)
        {
            rangeKm = config.Bind(Section, "RangeKilometers", DefaultRangeKm,
                new ConfigDescription("Maximum optical search distance in kilometers. Native visibility, terrain and target size still limit contacts.",
                    new AcceptableValueRange<float>(10f, 350f)));
            magnification = config.Bind(Section, "VisibilityMagnification", DefaultMagnification,
                new ConfigDescription("Multiplier for the native optical visibility of a contact.", new AcceptableValueRange<float>(1f, 40f)));
            scanInterval = config.Bind(Section, "ScanIntervalSeconds", DefaultSearchSeconds,
                new ConfigDescription("Time between the Fortress's own optical searches.", new AcceptableValueRange<float>(1f, 10f)));

            var type = typeof(FortressOptical);
            harmony.Patch(AccessTools.Method(typeof(TargetDetector), nameof(TargetDetector.InVisualRange)),
                postfix: new HarmonyMethod(type, nameof(ApplyOpticalRangeLimit)));
            harmony.Patch(AccessTools.Method(typeof(TargetCam), nameof(TargetCam.SetTargetCam)),
                postfix: new HarmonyMethod(type, nameof(FrameDistantContact)));
        }

        internal static void Configure(Aircraft aircraft, Transform[] nodes)
        {
            var aperture = nodes.FirstOrDefault(node => node.name == "Cockpit_Forward_Optics");
            if (aperture == null || aircraft.cockpit == null || SearchInterval?.FieldType != typeof(float))
                throw new InvalidOperationException("The Fortress optical aperture or native detector timing is unavailable.");

            var donor = aircraft.GetComponentsInChildren<Radar>(true).FirstOrDefault(radar => radar.GetAttachedUnit() == aircraft);
            var detector = aperture.gameObject.AddComponent<FortressOpticalDetector>();
            float scan = scanInterval?.Value ?? DefaultSearchSeconds;
            detector.Configure(aircraft, aperture, aircraft.cockpit, RangeMeters, magnification?.Value ?? DefaultMagnification);
            SearchInterval.SetValue(detector, scan);
            Plugin.Log.LogInfo($"Fortress native optical search: scan_point={aperture.name};donor_visual_m={donor?.GetVisualRange() ?? 0f:F0};" +
                $"range_m={detector.GetVisualRange():F0};donor_magnification={donor?.GetVisualMagnification() ?? 0f:F1};" +
                $"magnification={detector.GetVisualMagnification():F1};scan_s={scan:F1};target_cam_stock_far_m={StockTargetClip:F0};" +
                $"target_cam_visual_cap_m={TargetCameraClip(RangeMeters):F0};range_readout=native;terrain_los_and_faction=native.");
        }

        private static void ApplyOpticalRangeLimit(TargetDetector __instance, Unit target, ref bool __result)
        {
            if (__result && __instance is FortressOpticalDetector optical)
                __result = FastMath.InRange(optical.GetScanPoint().GlobalPosition(), target.GlobalPosition(), optical.GetVisualRange());
        }

        private static float TargetCameraClip(float distance)
        {
            float ceiling = Mathf.Max(StockTargetClip, RangeMeters + CameraClipStep);
            float desired = Mathf.Ceil((distance + CameraClipStep) / CameraClipStep) * CameraClipStep;
            return Mathf.Clamp(desired, StockTargetClip, ceiling);
        }

        // Keep the native video, target source, landing mode, IR logic and distance readout.
        // This also covers a native TargetCam supplied by an attached pod on the Fortress.
        private static void FrameDistantContact(TargetCam __instance, Aircraft ___aircraft, Camera ___cam,
            TargetCam.CamMode ___currentMode, List<Unit> ___targetList, ref float ___targetFOV)
        {
            if (___aircraft?.definition?.jsonKey != AircraftRegistry.Key || ___cam == null || !___cam.enabled ||
                ___currentMode == TargetCam.CamMode.landingMode) return;

            float distance = __instance.GetDist();
            if (!float.IsFinite(distance) || distance <= 0f) return;
            float clip = TargetCameraClip(distance);
            if (Mathf.Abs(___cam.farClipPlane - clip) >= 1f) ___cam.farClipPlane = clip;
            if (distance > StockTargetClip && ___targetFOV <= .25f && ___targetList?.Count == 1 && ___targetList[0] != null)
                ___targetFOV = Mathf.Clamp(___targetList[0].definition.length * 75f / distance, .035f, .25f);
        }
    }
}
