using System;
using System.Collections.Generic;
using System.Linq;
using HarmonyLib;
using Mirage;
using NuclearOption.SavedMission;
using UnityEngine;

namespace DFB.Fortress
{
    internal static class FortressDirectionalJammers
    {
        internal const string MountKey = "DFB_Fortress_DirectionalECM";
        internal const string InfoKey = MountKey + "_Info";
        internal const int PodsPerWing = 4;
        internal const int PodCount = 2 * PodsPerWing;
        internal const float RangeMetres = 100000f, PeakOutput = 1.8f, MidRangeOutput = 1.25f, OuterEdgeOutput = .45f;
        private const string LegacyMountKey = "DFB_Fortress_AB4_JammingPod";
        private const string StockKey = "JammingPod1";
        internal static WeaponMount FixedMount { get; private set; }
        internal static readonly System.Reflection.FieldInfo RangeFalloff = AccessTools.DeclaredField(typeof(JammingPod), "rangeFalloff");
        private static readonly HashSet<WeaponManager> updatingNativeLoadout = new HashSet<WeaponManager>();

        internal static void Configure(Encyclopedia encyclopedia, Aircraft aircraft, AircraftDefinition definition,
            Transform[] nodes, Transform templates)
        {
            var donor = encyclopedia.weaponMounts.SingleOrDefault(mount => mount != null && mount.jsonKey == StockKey);
            var manager = aircraft.weaponManager;
            if (donor?.prefab == null || donor.info == null || !donor.info.jammer || donor.countermeasure ||
                donor.ammo != 1 || manager.hardpointSets.Length != PayloadRegistry.JammingSetIndex ||
                Encyclopedia.WeaponLookup.ContainsKey(MountKey) || Encyclopedia.WeaponLookup.ContainsKey(LegacyMountKey))
                throw new InvalidOperationException("The Fortress directional jammers require the native radar-jamming component template.");

            var mount = UnityEngine.Object.Instantiate(donor);
            mount.name = MountKey;
            mount.jsonKey = MountKey;
            mount.mountName = "Fortress Directional ECM";
            mount.emptyCost = 0f;
            mount.emptyMass = mount.mass = 0f;
            mount.dontAutomaticallyAddToEncyclopedia = true;
            var info = UnityEngine.Object.Instantiate(donor.info);
            info.name = InfoKey;
            info.weaponName = mount.mountName;
            info.shortName = "FORTRESS ECM";
            info.description = "Eight fixed directional emitters. Automatically jam visible hostile radars with a tracked contact. " +
                "Select this station for manual operation. Maximum engagement distance 100 km.";
            var requirements = info.targetRequirements;
            requirements.maxRange = RangeMetres;
            info.targetRequirements = requirements;
            info.SetMassPerRound(0f);
            info.SetCostPerRound(0f);
            mount.info = info;
            var template = UnityEngine.Object.Instantiate(donor.prefab, templates, false);
            template.name = MountKey + "_Mount";
            template.transform.localPosition = Vector3.zero;
            template.transform.localRotation = Quaternion.identity;
            template.SetActive(true);
            mount.prefab = template;
            FixedMount = mount;
            var pod = template.GetComponentsInChildren<JammingPod>(true).Single();
            var direction = AccessTools.DeclaredField(typeof(JammingPod), "directionTransform")?.GetValue(pod) as Transform;
            if (direction == null || !direction.IsChildOf(template.transform))
                throw new InvalidOperationException("The native directional jammer's alignment transform is missing.");
            direction.position = template.transform.position;
            pod.info = info;
            var falloff = new AnimationCurve(new Keyframe(0f, PeakOutput),
                new Keyframe(.5f * RangeMetres, MidRangeOutput), new Keyframe(RangeMetres, OuterEdgeOutput),
                new Keyframe(RangeMetres + 1f, 0f));
            RangeFalloff.SetValue(pod, falloff);
            pod.gameObject.AddComponent<FortressDirectionalJammerSupport>().SetTemplate(pod);
            foreach (var renderer in template.GetComponentsInChildren<Renderer>(true)) renderer.enabled = false;
            foreach (var collider in template.GetComponentsInChildren<Collider>(true)) collider.enabled = false;

            var equipment = new HardpointSet
            {
                name = "Fortress fixed ECM",
                precludingHardpointSets = new List<byte>(),
                weaponOptions = new List<WeaponMount> { mount },
            };
            var wingParts = aircraft.GetComponentsInChildren<AeroPart>(true);
            var pylonOptions = AccessTools.DeclaredField(typeof(Hardpoint), "pylonOptions");
            foreach (bool port in new[] { true, false })
            {
                string side = port ? "L" : "R";
                var wing = wingParts.Single(part => part.name == "wing2_" + side && part.parentUnit == aircraft);
                string lensName = port ? "Crank_Navigation_Light_-1_Nav_Red" : "Crank_Navigation_Light_1_Nav_Green";
                var lens = nodes.Single(node => node.name == lensName);
                var lensMesh = lens.GetComponent<MeshFilter>()?.sharedMesh;
                if (lens.parent != nodes[0] || lensMesh == null)
                    throw new InvalidOperationException("A fixed crank module datum is missing: " + lensName);
                var moduleCenter = lens.TransformPoint(lensMesh.bounds.center);
                for (int station = 0; station < PodsPerWing; station++)
                {
                    string suffix = side + "_" + station;
                    // Four emitters share the original crank housing. Separate
                    // their origins slightly within the housing for line of sight.
                    var moduleOffset = new Vector3((station % 2 == 0 ? -1f : 1f) * (port ? -1f : 1f) * .08f,
                        -.10f, station < 2 ? -.17f : .17f);
                    var anchor = new GameObject("Fortress_Directional_ECM_" + suffix).transform;
                    anchor.SetPositionAndRotation(moduleCenter + aircraft.transform.TransformVector(moduleOffset),
                        aircraft.transform.rotation);
                    anchor.SetParent(wing.transform, true);
                    var hardpoint = new Hardpoint
                    {
                        transform = anchor, part = wing, HardpointIndex = -1, bayDoors = Array.Empty<BayDoor>(),
                        BuiltInWeapons = Array.Empty<Weapon>(), BuiltInTurrets = Array.Empty<Turret>(),
                    };
                    pylonOptions.SetValue(hardpoint, Array.CreateInstance(pylonOptions.FieldType.GetElementType(), 0));
                    equipment.hardpoints.Add(hardpoint);
                }
            }

            var parameters = definition.aircraftParameters;
            var jammerMount = Loadout.Mount.FromWeaponMountSafe(mount);
            foreach (var loadout in FortressLoadouts.Presets(parameters))
            {
                if (loadout.mounts.Count != PayloadRegistry.JammingSetIndex)
                    throw new InvalidOperationException("A Fortress loadout changed length ahead of its fixed directional equipment slot.");
                loadout.mounts.Add(jammerMount);
            }
            manager.hardpointSets = manager.hardpointSets.Append(equipment).ToArray();
            ((INetworkDefinition)mount).LookupIndex = encyclopedia.IndexLookup.Count;
            encyclopedia.IndexLookup.Add(mount);
            encyclopedia.weaponMounts.Add(mount);
            Encyclopedia.WeaponLookup.Add(MountKey, mount);
            Encyclopedia.WeaponLookup.Add(LegacyMountKey, mount);
            aircraft.gameObject.AddComponent<FortressAutomaticJammer>().SetOwner(aircraft);

            float power = (float)AccessTools.DeclaredField(typeof(JammingPod), "power").GetValue(pod);
            Plugin.Log.LogInfo($"Fortress directional jammers: mount={MountKey};native_power_kw={power:F1}x{PodCount};" +
                $"native_range_m={info.targetRequirements.maxRange:F0};peak_output={PeakOutput:F2};at_50_km={MidRangeOutput:F2};" +
                $"at_100_km={OuterEdgeOutput:F2};supports=wing2_L,wing2_R;slot={PayloadRegistry.JammingSetIndex};" +
                $"group_empty_mass_kg={PodCount*mount.emptyMass:F1};group_empty_price_m={PodCount*mount.emptyCost:F6}.");
        }

        internal static void Install(Harmony harmony)
        {
            var patch = typeof(FortressDirectionalJammers);
            harmony.Patch(AccessTools.DeclaredMethod(typeof(Weapon), nameof(Weapon.AttachToHardpoint)),
                postfix: new HarmonyMethod(patch, nameof(BindMountedSupport)));
            harmony.Patch(AccessTools.DeclaredMethod(typeof(JammingPod), nameof(JammingPod.Fire)),
                prefix: new HarmonyMethod(patch, nameof(CheckWingSupport)));
            harmony.Patch(AccessTools.DeclaredMethod(typeof(JammingPod), "FixedUpdate"),
                prefix: new HarmonyMethod(patch, nameof(CheckWingSupport)));
            harmony.Patch(AccessTools.DeclaredMethod(typeof(WeaponManager), nameof(WeaponManager.InitializeWeaponManager)),
                prefix: new HarmonyMethod(patch, nameof(InitializeLoadout)));
            harmony.Patch(AccessTools.DeclaredMethod(typeof(WeaponManager), nameof(WeaponManager.SpawnWeapons)),
                prefix: new HarmonyMethod(patch, nameof(SpawnWithFixedEquipment)));
            harmony.Patch(AccessTools.DeclaredMethod(typeof(LoadoutSelector), nameof(LoadoutSelector.GenerateLoadoutFromDropdowns)),
                postfix: new HarmonyMethod(patch, nameof(IncludeInMenuLoadout)));
        }

        private static void BindMountedSupport(Weapon __instance, Aircraft aircraft, Hardpoint hardpoint, WeaponMount weaponMount)
        {
            if (__instance is JammingPod pod && weaponMount?.jsonKey == MountKey)
                pod.GetComponent<FortressDirectionalJammerSupport>()?.Bind(aircraft, hardpoint?.part);
        }

        private static bool CheckWingSupport(JammingPod __instance)
        {
            var support = __instance.GetComponent<FortressDirectionalJammerSupport>();
            if (support == null) return true;
            var target = __instance.GetTarget();
            if (support.CanOperate && (target == null || !FastMath.OutOfRange(target.GlobalPosition(),
                __instance.attachedUnit.GlobalPosition(), RangeMetres))) return true;
            support.Stop();
            return false;
        }

        private static void InitializeLoadout(WeaponManager __instance, Aircraft ___aircraft)
        {
            EnsureFixedEquipment(__instance, ___aircraft);
        }

        private static bool SpawnWithFixedEquipment(WeaponManager __instance, Aircraft ___aircraft)
        {
            if (updatingNativeLoadout.Contains(__instance)) return false;
            EnsureFixedEquipment(__instance, ___aircraft);
            return true;
        }

        private static void EnsureFixedEquipment(WeaponManager manager, Aircraft aircraft)
        {
            if (aircraft?.definition?.jsonKey != AircraftRegistry.Key || aircraft.networked && !aircraft.IsServer ||
                manager.hardpointSets?.Length != PayloadRegistry.LoadoutSetCount || FixedMount == null ||
                updatingNativeLoadout.Contains(manager))
                return;
            int index = PayloadRegistry.JammingSetIndex;
            var choices = aircraft.loadout?.mounts;
            if (choices == null || choices.Count == PayloadRegistry.LoadoutSetCount && choices[index].WeaponMount == FixedMount)
                return;

            var updated = aircraft.loadout.Clone();
            IncludeFixedEquipment(updated);
            updatingNativeLoadout.Add(manager);
            try { aircraft.Networkloadout = updated; }
            finally { updatingNativeLoadout.Remove(manager); }
        }

        internal static void IncludeFixedEquipment(Loadout loadout)
        {
            if (loadout == null || FixedMount == null) return;
            var mounts = loadout.mounts;
            int count = PayloadRegistry.LoadoutSetCount;
            // An earlier build added a drone slot after the fixed ECM station.
            if (mounts.Count > count) mounts.RemoveRange(count, mounts.Count - count);
            while (mounts.Count < count) mounts.Add(Loadout.Mount.Empty);
            loadout.SetWeapon(PayloadRegistry.JammingSetIndex, FixedMount);
        }

        private static void IncludeInMenuLoadout(Aircraft ___aircraft, Loadout __result)
        {
            if (___aircraft?.definition?.jsonKey == AircraftRegistry.Key)
                IncludeFixedEquipment(__result);
        }
    }

    public sealed class FortressDirectionalJammerSupport : MonoBehaviour
    {
        [SerializeField] private JammingPod pod;
        private Aircraft aircraft;
        private UnitPart wing;

        internal bool CanOperate => pod != null && aircraft != null && pod.attachedUnit == aircraft && !aircraft.disabled &&
            wing != null && wing.parentUnit == aircraft && wing.hitPoints > 0f && !wing.IsDetached();

        internal void SetTemplate(JammingPod instance) => pod = instance;

        internal void Bind(Aircraft owner, UnitPart support)
        {
            Unsubscribe();
            aircraft = owner;
            wing = support;
            if (wing != null)
            {
                wing.onApplyDamage += OnWingDamage;
                wing.OnDetach += OnWingDetached;
            }
            if (!CanOperate) Stop();
        }

        internal void Stop()
        {
            if (pod == null) return;
            pod.SetTarget(null);
            pod.enabled = false;
        }

        private void OnWingDamage(UnitPart.OnApplyDamage damage)
        {
            if (!CanOperate) Stop();
        }

        private void OnWingDetached(UnitPart part) => Stop();

        private void Unsubscribe()
        {
            if (wing == null) return;
            wing.onApplyDamage -= OnWingDamage;
            wing.OnDetach -= OnWingDetached;
        }

        private void OnDestroy() => Unsubscribe();
    }
}
