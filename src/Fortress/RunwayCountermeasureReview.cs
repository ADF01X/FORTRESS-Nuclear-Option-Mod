using System;
using System.Collections;
using System.Linq;
using HarmonyLib;
using UnityEngine;

namespace DFB.Fortress
{
    public sealed partial class RunwayProbe
    {
        private IEnumerator VerifyNativeFlares(Action<bool> completed)
        {
            const int ports = FortressFlareDispenser.OutletCount, modules = FortressFlareDispenser.Modules, roundsPerVolley = 2;
            int capacity = FortressFlareDispenser.Capacity;
            const float minimumVolleySpacing = .24f;
            var fixture = aircraft;
            if (!IsUnownedReviewAircraft(fixture) || fixture.disabled)
            {
                Record("native_flares", "FAIL: isolated unowned runway aircraft unavailable");
                completed(false);
                yield break;
            }

            // Native AeroPart ownership can unparent flight components from the prefab root.
            var active = Resources.FindObjectsOfTypeAll<FlareEjector>().Where(ejector =>
                ejector != null && ejector.aircraft == fixture && ejector.gameObject.activeInHierarchy).ToArray();
            var emitter = active.Length == 1 ? active[0] : null;
            var pointsField = AccessTools.Field(typeof(FlareEjector), "ejectionPoints");
            var soundField = AccessTools.Field(typeof(FlareEjector.EjectionPoint), "sound");
            var intervalField = AccessTools.Field(typeof(FlareEjector), "ejectionInterval");
            var groupingField = AccessTools.Field(typeof(FlareEjector), "ejectionGrouping");
            var indexField = AccessTools.Field(typeof(FlareEjector), "ejectionIndex");
            var lastFireField = AccessTools.Field(typeof(FlareEjector), "lastEjectionTime");
            var points = emitter == null ? null : pointsField?.GetValue(emitter) as FlareEjector.EjectionPoint[];
            float interval = emitter != null && intervalField?.GetValue(emitter) is float storedInterval ? storedInterval : -1f;
            int grouping = emitter != null && groupingField?.GetValue(emitter) is int storedGrouping ? storedGrouping : -1;
            var fireMethod = AccessTools.Method(typeof(FlareEjector), nameof(FlareEjector.Fire));
            var patches = fireMethod != null ? Harmony.GetPatchInfo(fireMethod) : null;
            bool refillPatch = patches?.Postfixes.Any(patch => patch.owner == "com.WI.infiniteflares") == true;

            bool SameFixture() => IsUnownedReviewAircraft(fixture) && !fixture.disabled &&
                emitter != null && emitter.aircraft == fixture && emitter.gameObject.activeInHierarchy;
            Component NativeEjectionSound(FlareEjector.EjectionPoint point) => soundField.GetValue(point) as Component;

            if (!SameFixture() || points == null || soundField == null || indexField == null || lastFireField == null ||
                grouping != roundsPerVolley || !float.IsFinite(interval) || interval <= 0f || interval > 1f ||
                points.Length != ports || emitter.GetAmmo() != capacity ||
                emitter.GetMaxAmmo() != capacity || points.Any(point => point == null || point.transform == null ||
                    point.transform.parent == null || point.part == null || point.part.rb == null || NativeEjectionSound(point) != null) ||
                points.Select(point => point.transform).Distinct().Count() != ports ||
                points.GroupBy(point => point.transform.parent).Count() != modules ||
                points.GroupBy(point => point.transform.parent).Any(group => group.Count() != ports / modules))
            {
                Record("native_flares", $"FAIL: unexpected native flare setup;emitters={active.Length};" +
                    $"ports={points?.Length ?? 0};ammo={emitter?.GetAmmo() ?? -1};capacity={emitter?.GetMaxAmmo() ?? -1};" +
                    $"grouping={grouping};interval_s={interval:F3};external_refill={refillPatch}");
                completed(false);
                yield break;
            }

            bool rearmed = false;
            string failure = null;
            float spacing = Mathf.Max(minimumVolleySpacing, interval + 2f * Time.fixedDeltaTime);
            float nextVolley = Mathf.Max(Time.timeSinceLevelLoad, (float)lastFireField.GetValue(emitter) + spacing);
            float deadline = Time.realtimeSinceStartup + 7f;
            int debit = 0, externalRefillRounds = 0, ammoBeforeRearm = capacity, redFlares = 0;
            try
            {
                for (int volley = 0; volley < modules / roundsPerVolley; volley++)
                {
                    while (SameFixture() && Time.timeSinceLevelLoad < nextVolley && Time.realtimeSinceStartup < deadline)
                        yield return null;
                    if (!SameFixture() || Time.realtimeSinceStartup >= deadline)
                    {
                        failure = "fixture changed or live simulation stalled before a volley";
                        break;
                    }

                    int before = emitter.GetAmmo();
                    int beforeIndex = (int)indexField.GetValue(emitter);
                    emitter.Fire();
                    int afterCall = emitter.GetAmmo();
                    int afterIndex = (int)indexField.GetValue(emitter);
                    // Infinite Flares can credit ammunition in a Fire postfix, before the
                    // scheduled native coroutine deducts the cartridges on the fixed step.
                    int expectedAfterCall = refillPatch ? Mathf.Min(before + roundsPerVolley, capacity) : before;
                    int expected = afterCall - roundsPerVolley;
                    nextVolley = (float)lastFireField.GetValue(emitter) + spacing;
                    if (afterCall != expectedAfterCall || afterIndex != (beforeIndex + roundsPerVolley) % points.Length)
                    {
                        failure = $"volley {volley + 1} was not accepted as expected;ammo_before={before};" +
                            $"ammo_after_call={afterCall};index={beforeIndex}->{afterIndex};" +
                            $"interval_s={interval:F3};time_scale={Time.timeScale:F2};" +
                            $"native_trigger={fixture.countermeasureTrigger};external_refill={refillPatch}";
                        break;
                    }
                    // EjectFlare waits for a fixed step before spawning its native IRFlare and sound.
                    while (SameFixture() && emitter.GetAmmo() > expected && Time.realtimeSinceStartup < deadline)
                        yield return null;
                    if (!SameFixture() || emitter.GetAmmo() != expected)
                    {
                        failure = $"native volley {volley + 1} missed fixed-step debit;ammo_before={before};" +
                            $"ammo_after_call={afterCall};ammo_after_fixed={emitter?.GetAmmo() ?? -1};expected={expected};" +
                            $"interval_s={interval:F3};time_scale={Time.timeScale:F2};external_refill={refillPatch}";
                        break;
                    }
                    debit+=afterCall-emitter.GetAmmo();
                    externalRefillRounds+=afterCall-before;
                    redFlares = Mathf.Max(redFlares, FindObjectsOfType<IRFlare>().Count(flare => FortressFlareDispenser.IsRedFlareOf(flare, fixture)));
                    Record("native_flare_volley", $"index={volley + 1};ammo_before={before};ammo_after_call={afterCall};" +
                        $"ammo_after_fixed={emitter.GetAmmo()};outlet_index={beforeIndex}->{afterIndex};external_refill={refillPatch}");
                }

                if (failure == null)
                {
                    var visited = points.Where(point =>
                        NativeEjectionSound(point) is Component sound && sound != null && sound.transform == point.transform).ToArray();
                    if (visited.Length != modules || !visited.SequenceEqual(points.Take(modules)) ||
                        visited.Select(point => point.transform.parent).Distinct().Count() != modules)
                        failure = $"expected one native ejection per flare module;visited={visited.Length}";
                }
            }
            finally
            {
                if (SameFixture())
                {
                    ammoBeforeRearm = emitter.GetAmmo();
                    emitter.Rearm(fixture, fixture);
                    rearmed = ammoBeforeRearm < capacity && emitter.GetAmmo() == capacity && emitter.GetMaxAmmo() == capacity;
                }
            }

            bool passed = failure == null && rearmed && debit == modules && capacity + externalRefillRounds - debit == ammoBeforeRearm;
            Record("native_red_flares", $"{(redFlares >= roundsPerVolley ? "PASS_RED_CORE_AND_LIGHT" : "FAIL")};observed={redFlares};" +
                $"emission_hdr={FortressFlareDispenser.FlareEmission:F1};light_intensity={FortressFlareDispenser.FlareLightIntensity:F1}");
            Record("native_flares", passed
                ? $"PASS_ALL_FLARE_MODULES;ports={ports};modules={modules};fired={debit};capacity={capacity};rearmed={rearmed};" +
                  $"external_refill={refillPatch};external_credit={externalRefillRounds};ammo_before_rearm={ammoBeforeRearm}"
                : $"FAIL: {failure ?? "native debit or rearm check failed"};debit={debit};rearmed={rearmed}");
            completed(passed && redFlares >= roundsPerVolley);
        }
    }
}
