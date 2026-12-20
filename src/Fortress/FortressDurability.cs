using System;
using System.Linq;
using BepInEx.Configuration;
using HarmonyLib;
using UnityEngine;

namespace DFB.Fortress
{
    internal static class FortressDurability
    {
        private const float ImpactThresholdScale = 1.45f;
        private const float ImpactSeverityScale = .60f;
        private const float DefaultShockwavePressureMultiplier = .15f;
        private const float DefaultOverpressureToleranceMultiplier = 8f;
        private static ConfigEntry<float> shockwavePressure, overpressureTolerance;
        private static readonly System.Reflection.FieldInfo ImpactSettings = AccessTools.Field(typeof(UnitPart), "impactDamage");

        internal static float ShockwavePressureMultiplier => shockwavePressure?.Value ?? DefaultShockwavePressureMultiplier;
        internal static float OverpressureToleranceMultiplier => overpressureTolerance?.Value ?? DefaultOverpressureToleranceMultiplier;

        internal static void BindSettings(ConfigFile config)
        {
            FortressGearStrength.BindSettings(config);
            shockwavePressure = config.Bind("Fortress Balance", "ShockwavePressureMultiplier", DefaultShockwavePressureMultiplier,
                new ConfigDescription("Fortress-only pressure input to native shockwave damage and impulse calculations.",
                    new AcceptableValueRange<float>(.05f, 1f)));
            overpressureTolerance = config.Bind("Fortress Balance", "OverpressureToleranceMultiplier", DefaultOverpressureToleranceMultiplier,
                new ConfigDescription("Fortress-only multiplier for native exposed part and engine overpressure tolerance.",
                    new AcceptableValueRange<float>(1f, 20f)));
        }

        internal static void ConfigureImpact(UnitPart[] parts)
        {
            if (ImpactSettings?.FieldType != typeof(ImpactDamage))
                throw new InvalidOperationException("The native structural impact settings were not found.");
            int changed = 0;
            foreach (var part in parts)
            {
                var donor = (ImpactDamage)ImpactSettings.GetValue(part);
                if (donor == null || donor.threshold <= 0f) continue;
                ImpactSettings.SetValue(part, new ImpactDamage
                {
                    threshold = donor.threshold * ImpactThresholdScale,
                    multiplier = donor.multiplier * ImpactSeverityScale
                });
                changed++;
            }
            Plugin.Log.LogInfo($"Fortress durability: impact_parts={changed};impact_threshold_factor={ImpactThresholdScale:F2};" +
                $"impact_damage_factor={ImpactSeverityScale:F2};shockwave_pressure_factor={ShockwavePressureMultiplier:F2};" +
                $"armor_overpressure_limit_factor={OverpressureToleranceMultiplier:F2}.");
        }

        internal static void Install(Harmony harmony)
        {
            FortressGearStrength.Install(harmony);
            var type = typeof(FortressDurability);
            HarmonyMethod Prefix(string method) => new HarmonyMethod(type, method);
            harmony.Patch(AccessTools.DeclaredMethod(typeof(AeroPart), "OnCollisionEnter"), prefix: Prefix(nameof(SampleCollision)));
            harmony.Patch(AccessTools.DeclaredMethod(typeof(UnitPart), nameof(UnitPart.TakeShockwave)), prefix: Prefix(nameof(PartShockwave)));
            harmony.Patch(AccessTools.DeclaredMethod(typeof(AeroPart), nameof(AeroPart.TakeShockwave)), prefix: Prefix(nameof(PartShockwave)));
            var influenced = AccessTools.Inner(typeof(Shockwave), "InfluencedObject");
            var shockwave = influenced == null ? null : AccessTools.DeclaredMethod(influenced, "HasShockwaveReached");
            if (shockwave == null || AccessTools.Field(influenced, "collider")?.FieldType != typeof(Collider))
                throw new InvalidOperationException("The native influenced-object shockwave route is unavailable.");
            harmony.Patch(shockwave, prefix: Prefix(nameof(ColliderShockwave)));
        }

        private static bool IsFortress(Unit owner) => owner is Aircraft aircraft && aircraft != null &&
            AircraftRegistry.Definition != null && aircraft.definition == AircraftRegistry.Definition;

        private static void SampleCollision(AeroPart __instance, Collision collision)
        {
            var unit = __instance.parentUnit;
            if (!IsFortress(unit)) return;
            unit.GetComponent<FortressSpawnMonitor>()?.ObserveCollision(__instance, collision);
            unit.GetComponent<FortressCrashWreck>()?.ObserveCollision(__instance, collision);
        }

        private static void PartShockwave(UnitPart __instance, ref float overpressure)
        {
            if (IsFortress(__instance.parentUnit) && !__instance.IsDetached())
                overpressure *= ShockwavePressureMultiplier;
        }

        private static void ColliderShockwave(Collider ___collider, ref float overpressure)
        {
            if (___collider == null) return;
            var part = ___collider.GetComponentInParent<UnitPart>();
            if (part != null)
            {
                if (IsFortress(part.parentUnit) && !part.IsDetached()) overpressure *= ShockwavePressureMultiplier;
                return;
            }
            if (___collider.TryGetComponent<IDamageable>(out var damageable) && IsFortress(damageable.GetUnit()))
                overpressure *= ShockwavePressureMultiplier;
        }
    }

    public sealed class FortressSpawnMonitor : MonoBehaviour
    {
        internal const float SampleSeconds = 2f;
        private static readonly System.Reflection.FieldInfo PartHealth = AccessTools.Field(typeof(UnitPart), "hitPoints");
        private static readonly System.Reflection.FieldInfo EngineHealth = AccessTools.Field(typeof(Turbofan), "hitPoints");
        private Aircraft aircraft;
        private float start, peakG;
        private int expectedParts;
        private int collisions, ownContacts;
        private string strongestContact = "none";
        internal float LowestPartHealth { get; private set; } = 100f;
        internal float LowestEngineHealth { get; private set; } = 100f;
        internal int PartCount { get; private set; }
        internal int EngineCount { get; private set; }
        internal int DetachedParts { get; private set; }
        internal bool Completed { get; private set; }
        internal bool Healthy => Completed && expectedParts > 0 && PartCount == expectedParts && EngineCount == 2 && DetachedParts == 0 &&
                                 LowestPartHealth >= 99.95f && LowestEngineHealth >= 99.95f;

        internal void Configure(Aircraft owner)
        {
            aircraft = owner;
            expectedParts = owner.definition.unitPrefab.GetComponentsInChildren<UnitPart>(true).Length;
            start = Time.fixedTime;
            ReadHealth();
        }

        internal void ObserveCollision(AeroPart part, Collision collision)
        {
            if (aircraft == null || Completed || Time.fixedTime - start > SampleSeconds || part.rb == null) return;
            collisions++;
            var other = collision.collider;
            var otherPart = other != null ? other.GetComponentInParent<UnitPart>() : null;
            if (otherPart != null && otherPart.parentUnit == aircraft) ownContacts++;
            float impactG = collision.impulse.magnitude / (Time.fixedDeltaTime * part.rb.mass * 9.81f);
            if (impactG <= peakG) return;
            peakG = impactG;
            strongestContact = $"{part.name}->{other?.name ?? "unknown"};relative_speed_m_s={collision.relativeVelocity.magnitude:F2}";
        }

        private void ReadHealth()
        {
            if (aircraft == null || PartHealth == null || EngineHealth == null) return;
            var parts = aircraft.GetAllParts();
            PartCount = Math.Max(PartCount, parts.Count);
            int lost = 0;
            foreach (var part in parts)
            {
                if (part == null || part.IsDetached()) lost++;
                if (part != null) LowestPartHealth = Mathf.Min(LowestPartHealth, (float)PartHealth.GetValue(part));
            }
            DetachedParts = Math.Max(lost, DetachedParts);
            var engines = aircraft.engineStates.OfType<Turbofan>().ToArray();
            EngineCount = Math.Max(EngineCount, engines.Length);
            foreach (var engine in engines)
                LowestEngineHealth = Mathf.Min(LowestEngineHealth, (float)EngineHealth.GetValue(engine));
        }

        internal string Summary() => $"parts={PartCount};expected_parts={expectedParts};engines={EngineCount};detached={DetachedParts};" +
            $"minimum_part_hp={LowestPartHealth:F2};minimum_engine_hp={LowestEngineHealth:F2};" +
            $"collision_events={collisions};own_airframe_contacts={ownContacts};peak_impact_g={peakG:F2};strongest={strongestContact}";

        private void FixedUpdate()
        {
            ReadHealth();
            if (Time.fixedTime - start < SampleSeconds && aircraft != null && !aircraft.disabled) return;
            Completed = true;
            enabled = false;
            Plugin.Log.LogInfo($"Fortress initial deployment health: {(Healthy ? "PASS" : "FAIL")};{Summary()}");
        }
    }
}
