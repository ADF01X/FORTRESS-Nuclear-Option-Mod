using System;
using System.Globalization;
using System.Linq;
using BepInEx.Configuration;
using HarmonyLib;
using UnityEngine;

namespace DFB.Fortress
{
    internal static class FortressFlareDispenser
    {
        internal const int Modules = 12;
        internal const int PortsPerModule = 16;
        internal const int OutletCount = Modules * PortsPerModule;
        private const float EmissionGain = 1.55f;
        private const float LightGain = 1.85f;
        private static readonly Color RedFlame = new Color(1f, .014f, .005f);
        private static readonly int EmissionColor = Shader.PropertyToID("_EmissionColor");
        private static readonly System.Reflection.FieldInfo FlarePrefab = AccessTools.Field(typeof(FlareEjector), "flarePrefab");
        private static readonly System.Reflection.FieldInfo FlareParticles = AccessTools.Field(typeof(IRFlare), "flareParticles");
        private static readonly System.Reflection.FieldInfo SmokeParticles = AccessTools.Field(typeof(IRFlare), "smokeParticles");
        private static readonly System.Reflection.FieldInfo FlareLight = AccessTools.Field(typeof(IRFlare), "flareLight");
        private static readonly System.Reflection.FieldInfo FlareAircraft = AccessTools.Field(typeof(IRFlare), "aircraft");
        private static ConfigEntry<int> cartridgesPerOutlet;
        internal static float FlareEmission { get; private set; }
        internal static float FlareLightIntensity { get; private set; }
        internal static int Capacity => OutletCount * (cartridgesPerOutlet?.Value ?? 8);

        internal static void BindSettings(ConfigFile config)
        {
            cartridgesPerOutlet = config.Bind("Fortress Countermeasures", "CartridgesPerOutlet", 8,
                new ConfigDescription($"Cartridges per each of {OutletCount} modeled outlets. The default is {OutletCount * 8:N0} flares.",
                    new AcceptableValueRange<int>(1, 64)));
        }

        internal static void Configure(Aircraft aircraft, Transform[] nodes, Transform templates)
        {
            var markers = nodes.Where(node => node.name.StartsWith("CM_", StringComparison.Ordinal) &&
                node.name.Contains("_Outlet_", StringComparison.Ordinal)).ToArray();
            if (markers.Length == 0) return;
            var outletGroups = markers.GroupBy(marker => marker.parent).ToArray();
            if (outletGroups.Length != Modules || outletGroups.Any(group => group.Count() != PortsPerModule))
                throw new InvalidOperationException($"Expected {Modules} Fortress countermeasure plates of {PortsPerModule} outlets each.");

            var ejector = aircraft.GetComponentsInChildren<FlareEjector>(true).Single();
            var pointsField = AccessTools.Field(typeof(FlareEjector), "ejectionPoints");
            var groupField = AccessTools.Field(typeof(FlareEjector), "ejectionGrouping");
            if (pointsField == null || groupField == null ||
                !(pointsField.GetValue(ejector) is FlareEjector.EjectionPoint[] originalPoints) ||
                originalPoints.Length == 0 || originalPoints.All(point => point.part == null))
                throw new InvalidOperationException("The native flare manager has no valid ejection owners.");
            var originalPart = originalPoints.First(point => point.part != null).part;
            var stockAmmo = ejector.ammo;
            var volley = (int)groupField.GetValue(ejector);
            int capacity = Capacity;
            if (stockAmmo <= 0 || volley <= 0 || capacity % volley != 0)
                throw new InvalidOperationException("Unexpected stock flare capacity or volley size.");

            foreach (var group in outletGroups)
            {
                var ordinals = group.Select(PortNumber).OrderBy(index => index);
                Vector3 axis;
                if (group.Key.name.Contains("_Lateral_", StringComparison.Ordinal))
                {
                    float side = Mathf.Sign(aircraft.transform.InverseTransformPoint(group.Key.position).x);
                    axis = side * aircraft.transform.right;
                }
                else
                {
                    float vertical = group.Key.name.Contains("_Dorsal_", StringComparison.Ordinal) ? 1f : -1f;
                    axis = vertical * aircraft.transform.up;
                }
                if (!ordinals.SequenceEqual(Enumerable.Range(1, PortsPerModule)) ||
                    group.Any(marker => Vector3.Dot(marker.forward, axis) < .65f))
                    throw new InvalidOperationException("Invalid Fortress flare outlet markers under " + group.Key.name);
            }

            // Every ordinal visits all mirrored module pairs before the next
            // outlet is selected. Native Fire, IRFlare and Rearm remain in charge.
            var points = markers.OrderBy(PortNumber).ThenBy(marker => marker.parent.name, StringComparer.Ordinal)
                .Select(marker => new FlareEjector.EjectionPoint { transform = marker, part = originalPart }).ToArray();
            pointsField.SetValue(ejector, points);
            ejector.ammo = capacity;
            AssignRedFlare(ejector, templates);
            Plugin.Log.LogInfo($"Fortress native IR flares: {Modules} modules × {PortsPerModule} outlets, " +
                $"capacity {stockAmmo} → {capacity}, native {volley}-round volley and rearm; " +
                $"red_core_hdr={FlareEmission:F1};red_light_intensity={FlareLightIntensity:F1}.");
        }

        private static void AssignRedFlare(FlareEjector ejector, Transform templates)
        {
            var donor = FlarePrefab?.GetValue(ejector) as GameObject;
            if (donor == null || donor.GetComponent<IRFlare>() == null || FlareParticles == null || FlareLight == null)
                throw new InvalidOperationException("The native IR flare visual template is missing.");
            // SpawnLocal instantiates this template for each native flare ejection.
            var tinted = UnityEngine.Object.Instantiate(donor, templates, false);
            tinted.name = "DFB_Fortress_Red_IRFlare";
            var native = tinted.GetComponent<IRFlare>();
            var core = FlareParticles.GetValue(native) as ParticleSystem;
            var smoke = SmokeParticles?.GetValue(native) as ParticleSystem;
            var light = FlareLight.GetValue(native) as Light;
            if (core == null || light == null)
                throw new InvalidOperationException("The native IR flare has no burning core or light.");
            foreach (var particle in core.GetComponentsInChildren<ParticleSystem>(true))
            {
                if (particle != core && smoke != null && particle.transform.IsChildOf(smoke.transform)) continue;
                var main = particle.main;
                main.startColor = Tint(main.startColor, RedFlame);
                var fade = particle.colorOverLifetime;
                if (fade.enabled) fade.color = Tint(fade.color, Color.white);
            }
            // The stock sparks shader adds HDR emission independently of vertex colour.
            var renderer = core.GetComponent<ParticleSystemRenderer>();
            var source = renderer?.sharedMaterial;
            if (source == null || !source.HasProperty(EmissionColor) || !source.IsKeywordEnabled("_EMISSION"))
                throw new InvalidOperationException("The native IR flare has no HDR emission material.");
            var material = new Material(source) { name = "DFB_Fortress_Red_Flare_Emission" };
            var emission = source.GetColor(EmissionColor);
            Color redEmission = RedFlame * (emission.maxColorComponent * EmissionGain);
            redEmission.a = emission.a;
            material.SetColor(EmissionColor, redEmission);
            renderer.sharedMaterial = material;
            light.color = RedFlame;
            light.intensity *= LightGain;
            FlareEmission = redEmission.r;
            FlareLightIntensity = light.intensity;
            tinted.SetActive(true);
            FlarePrefab.SetValue(ejector, tinted);
        }

        private static ParticleSystem.MinMaxGradient Tint(ParticleSystem.MinMaxGradient source, Color hue)
        {
            Color Recolor(Color value) => new Color(hue.r * value.maxColorComponent, hue.g * value.maxColorComponent,
                hue.b * value.maxColorComponent, value.a);
            Gradient RecolorGradient(Gradient sourceGradient)
            {
                var gradient = new Gradient { mode = sourceGradient.mode };
                gradient.SetKeys(sourceGradient.colorKeys.Select(key => new GradientColorKey(Recolor(key.color), key.time)).ToArray(),
                    sourceGradient.alphaKeys);
                return gradient;
            }
            switch (source.mode)
            {
                case ParticleSystemGradientMode.TwoColors:
                    return new ParticleSystem.MinMaxGradient(Recolor(source.colorMin), Recolor(source.colorMax));
                case ParticleSystemGradientMode.TwoGradients:
                    return new ParticleSystem.MinMaxGradient(RecolorGradient(source.gradientMin), RecolorGradient(source.gradientMax));
                case ParticleSystemGradientMode.Gradient:
                case ParticleSystemGradientMode.RandomColor:
                    return new ParticleSystem.MinMaxGradient(RecolorGradient(source.gradient)) { mode = source.mode };
                default:
                    return new ParticleSystem.MinMaxGradient(Recolor(source.color));
            }
        }

        internal static bool IsRedFlareOf(IRFlare flare, Aircraft owner)
        {
            if (flare == null || !Equals(FlareAircraft?.GetValue(flare), owner)) return false;
            var core = FlareParticles?.GetValue(flare) as ParticleSystem;
            var light = FlareLight?.GetValue(flare) as Light;
            if (core == null || light == null) return false;
            var material = core.GetComponent<ParticleSystemRenderer>()?.sharedMaterial;
            if (material == null || !material.HasProperty(EmissionColor)) return false;
            Color emission = material.GetColor(EmissionColor);
            bool Red(Color value) => value.r > .1f && value.r > 15f * Mathf.Max(value.g, value.b);
            return Red(light.color) && Red(core.main.startColor.Evaluate(.5f, .5f)) && Red(emission) &&
                Mathf.Approximately(emission.r, FlareEmission) && Mathf.Approximately(light.intensity, FlareLightIntensity);
        }

        private static int PortNumber(Transform marker) => int.Parse(
            marker.name.Substring(marker.name.LastIndexOf('_') + 1), CultureInfo.InvariantCulture);
    }
}
