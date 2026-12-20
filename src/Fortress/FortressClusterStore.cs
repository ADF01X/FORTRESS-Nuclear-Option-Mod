using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using HarmonyLib;
using TMPro;
using UnityEngine;

namespace DFB.Fortress
{
    internal static class FortressClusterStore
    {
        internal const int SubmunitionCount = 64;
        internal const float TargetAreaRadiusM = 1500f;
        internal static void Install(Harmony harmony)
        {
            harmony.Patch(AccessTools.Method(typeof(HUDBombingState), nameof(HUDBombingState.UpdateWeaponDisplay)),
                postfix: new HarmonyMethod(typeof(FortressClusterStore), nameof(LabelAreaAttack)));
            harmony.Patch(AccessTools.Method(typeof(Spawner), nameof(Spawner.SpawnMissile),
                    new[] { typeof(GameObject), typeof(Vector3), typeof(Quaternion), typeof(Vector3), typeof(Unit), typeof(Unit) }),
                postfix: new HarmonyMethod(typeof(FortressClusterStore), nameof(ObserveChild)));
        }

        private static void ObserveChild(Missile __result, Unit owner)
        {
            if (__result != null && owner != null)
                owner.GetComponent<FortressClusterEmission>()?.Observe(__result);
        }

        private static void LabelAreaAttack(Aircraft aircraft, WeaponStation ___weaponStation,
            TMP_Text ___ccipFallTime, TMP_Text ___ccrpFallTime)
        {
            if (aircraft?.definition != AircraftRegistry.Definition ||
                ___weaponStation?.WeaponInfo?.weaponName != PayloadRegistry.ConventionalBombDisplayName) return;
            foreach (var text in new[] { ___ccipFallTime, ___ccrpFallTime })
                if (text != null && !string.IsNullOrEmpty(text.text) && !text.text.EndsWith(" · AREA")) text.text += " · AREA";
        }

        internal static void Configure(Missile mother, WeaponInfo info)
        {
            var dispenser = mother.GetComponent<SubmunitionDispenser>();
            if (dispenser == null) throw new InvalidOperationException("The native cluster bomb dispenser is missing.");
            var kind = typeof(SubmunitionDispenser);
            var childInfo = AccessTools.Field(kind, "submunitionType").GetValue(dispenser) as WeaponInfo;
            if (childInfo?.weaponPrefab?.GetComponent<Missile>() == null)
                throw new InvalidOperationException("The native cluster bomb submunition is missing.");
            var original = AccessTools.Field(kind, "submunitions").GetValue(dispenser) as GameObject[];
            if (original == null || original.Length == 0) throw new InvalidOperationException("The native dispenser has no ejection anchors.");
            var positions = new GameObject[SubmunitionCount];
            mother.gameObject.AddComponent<FortressClusterEmission>();
            for (int i = 0; i < positions.Length; i++)
            {
                var marker = new GameObject("Fortress_Submunition_Anchor_" + i);
                marker.transform.SetParent(dispenser.transform, false);
                marker.transform.localPosition = new Vector3(i % 2 == 0 ? -.45f : .45f, 0f, -1.4f + 2.8f * i / (positions.Length - 1));
                positions[i] = marker;
            }
            AccessTools.Field(kind, "submunitions").SetValue(dispenser, positions);
            AccessTools.Field(kind, "detectionRange").SetValue(dispenser, TargetAreaRadiusM);
            AccessTools.Field(kind, "dispenseDistance").SetValue(dispenser, 2200f);
            AccessTools.Field(kind, "ejectInterval").SetValue(dispenser, .04f);
            float speed = (float)AccessTools.Field(kind, "ejectSpeed").GetValue(dispenser);
            AccessTools.Field(kind, "ejectSpeed").SetValue(dispenser, Mathf.Max(40f, speed));
            info.description = "Fortress area-attack cluster store. Lock a surface target before release. " +
                "64 native submunitions distribute among targets within 1.5 km of that target; this is the search area, not a guaranteed damage radius. " +
                "Individual mounted mass 1 t (1,000 kg).";
            Plugin.Log.LogInfo($"Fortress conventional cluster store: native_parent=Bomb_cluster1;native_child={childInfo.name};" +
                $"native_parent_anchors={original.Length};child_count={positions.Length};target_search_radius_m={TargetAreaRadiusM};" +
                "native_target_assignment=True;native_damage_and_network_spawn=True;nuclear_store_unchanged=True");
        }
    }

    public sealed class FortressClusterEmission : MonoBehaviour
    {
        internal readonly HashSet<Missile> Children = new HashSet<Missile>();
        internal void Observe(Missile child)
        {
            if (!Children.Add(child) || Children.Count != FortressClusterStore.SubmunitionCount) return;
            Plugin.Log.LogInfo($"Fortress cluster emission: actual_native_children={Children.Count};" +
                "native_spawner=True;damage_effectiveness_not_verified=True");
        }
    }
}
