using System;
using System.Collections;
using System.Linq;
using HarmonyLib;
using NuclearOption.Networking;
using NuclearOption.SavedMission;
using UnityEngine;

namespace DFB.Fortress
{
    public sealed partial class RunwayProbe
    {
        private IEnumerator VerifyWingMissileLaunches(Aircraft fixture, Action<bool> completed)
        {
            var original = fixture.loadout;
            var sets = fixture.weaponManager.hardpointSets;
            var racks = fixture.GetComponentsInChildren<Transform>(true).ToLookup(t => t.name);
            var rackModel = AircraftRegistry.Model.Nodes.Where(node => node.Kind == 18).ToArray();
            bool menus = CompositeWingRack.ValidateWingMenus(sets, out var menuEvidence);
            Record("wing_family_menus", $"{(menus ? "PASS_ONE_MAXIMUM_PER_FAMILY" : "FAIL")};{menuEvidence}");
            var cases = new[] { (SourceKey: "AAM2_single", PhysicalStation: 10, Adapter: "DFB_WingRack_catalog_F15EX_CFT_AAM2_x2"),
                (SourceKey: CompositeWingRack.Agm111SourceKey, PhysicalStation: 12, Adapter: "DFB_WingRack_catalog_Aryx_FastAShM1_internal_4x") };
            var spawnField = AccessTools.Field(typeof(Hardpoint), "spawnedPrefab");
            int passed = 0;
            try
            {
                foreach (var use in cases)
                {
                    int setIndex = PayloadRegistry.WingSetIndex(use.PhysicalStation);
                    var set = sets[setIndex];
                    var rackNode = rackModel.FirstOrDefault(node => Mathf.RoundToInt(node.Parameter) == use.PhysicalStation);
                    var rack = rackNode == null ? null : racks[rackNode.Name].FirstOrDefault();
                    Encyclopedia.WeaponLookup.TryGetValue(use.SourceKey, out var source);
                    var choice = source == null ? null : set.weaponOptions.SingleOrDefault(mount =>
                        CompositeWingRack.IsComposite(mount) && CompositeWingRack.Family(mount) == CompositeWingRack.Family(source));
                    if (!IsUnownedReviewAircraft(fixture) || fixture.disabled || source == null || choice == null || rack == null ||
                        rack.gameObject.activeSelf || original.mounts[setIndex].WeaponMount != null || spawnField == null || BombTestTerrainClearance(fixture.transform.position) < 35f)
                    {
                        Record("wing_missile", $"FAIL;source={use.SourceKey};fixture={IsUnownedReviewAircraft(fixture)};" +
                            $"source_found={source != null};adapter={choice?.jsonKey};rack_empty={(rack != null && !rack.gameObject.activeSelf)};" +
                            $"clearance_m={BombTestTerrainClearance(fixture.transform.position):F1}");
                        continue;
                    }

                    var loaded = original.Clone();
                    loaded.SetWeapon(setIndex, choice);
                    fixture.Networkloadout = loaded;
                    yield return new WaitForEndOfFrame();
                    yield return new WaitForEndOfFrame();
                    if (!IsUnownedReviewAircraft(fixture)) break;

                    var mount = spawnField.GetValue(set.hardpoints.Single()) as GameObject;
                    var hardware = mount == null ? null : mount.GetComponent<FortressCompositeRackVisual>();
                    var fittedFurniture = mount == null ? Array.Empty<MeshRenderer>() : mount.GetComponentsInChildren<MeshRenderer>(false);
                    int shoeCount = fittedFurniture.Count(renderer => renderer.enabled &&
                        renderer.name.StartsWith("DFB_MeasuredRailSeat_", StringComparison.Ordinal));
                    int beamCount = fittedFurniture.Count(renderer => renderer.enabled &&
                        renderer.name.StartsWith("DFB_SupportBeam_", StringComparison.Ordinal));
                    var station = fixture.weaponStations.SingleOrDefault(bank => bank.WeaponInfo == choice.info);
                    var stores = mount == null ? Array.Empty<MountedMissile>() : mount.GetComponentsInChildren<MountedMissile>(false);
                    bool fitted = choice.jsonKey == use.Adapter && choice.ammo == 4 && shoeCount == 4 && beamCount == 2 &&
                        stores.Length == choice.ammo && station != null && station.Ammo == choice.ammo &&
                        stores.All(store => station.Weapons.Contains(store) && store.GetAmmoLoaded() == 1) &&
                        rack.gameObject.activeInHierarchy && hardware != null && !hardware.Hidden && set.mount.WeaponMount == choice &&
                        set.hardpoints[0].HardpointIndex == use.PhysicalStation;
                    bool launched = false, cleaned = false, retainedAfterShot = false, adapterRetained = false;
                    bool visibleUntilLast = true;
                    int launchCount = 0;
                    if (fitted)
                    {
                        var expected = (Unit)source.info.weaponPrefab.GetComponent<Missile>();
                        var before = FindObjectsOfType<Missile>().ToHashSet();
                        var projectiles = new System.Collections.Generic.List<Missile>();
                        try
                        {
                            for (int round = 0; round < choice.ammo && IsUnownedReviewAircraft(fixture); round++)
                            {
                                station.LaunchMount(fixture, null, default);
                                float deadline = Time.realtimeSinceStartup + 3f;
                                Missile projectile = null;
                                while (projectile == null && IsUnownedReviewAircraft(fixture) && Time.realtimeSinceStartup < deadline)
                                {
                                    yield return null;
                                    projectile = FindObjectsOfType<Missile>().FirstOrDefault(missile => !before.Contains(missile) &&
                                        missile.owner == fixture && ((Unit)missile).definition == expected.definition);
                                }
                                if (projectile == null) break;
                                before.Add(projectile);
                                projectiles.Add(projectile);
                                yield return new WaitForEndOfFrame();
                                int remaining = choice.ammo - round - 1;
                                if (station.Ammo != remaining || stores.Sum(store => store.GetAmmoLoaded()) != remaining) break;
                                launchCount++;
                                if (remaining > 0) visibleUntilLast &= rack.gameObject.activeSelf && !hardware.Hidden;
                            }
                            launched = launchCount == choice.ammo && station.Ammo == 0;
                        }
                        finally
                        {
                            foreach (var projectile in projectiles)
                                if (projectile != null && projectile.IsServer && projectile.Identity != null && projectile.owner == fixture)
                                    NetworkManagerNuclearOption.i.ServerObjectManager.Destroy(projectile.Identity);
                            cleaned = projectiles.All(projectile => projectile == null || !projectile.gameObject.activeInHierarchy || !projectile.IsServer);
                        }
                        var verifyBy = Time.realtimeSinceStartup + 1f;
                        do
                        {
                            yield return new WaitForEndOfFrame();
                            adapterRetained = !hardware.Hidden;
                            retainedAfterShot = rack.gameObject.activeSelf && adapterRetained;
                        } while (!retainedAfterShot && IsUnownedReviewAircraft(fixture) && Time.realtimeSinceStartup < verifyBy);
                    }

                    if (!IsUnownedReviewAircraft(fixture)) break;
                    fixture.Networkloadout = original;
                    yield return new WaitForEndOfFrame();
                    bool unloaded = set.mount.WeaponMount == null && !rack.gameObject.activeSelf &&
                        !fixture.weaponStations.Any(bank => bank.WeaponInfo == choice.info);
                    bool success = fitted && launched && visibleUntilLast && retainedAfterShot && unloaded && cleaned;
                    if (success) passed++;
                    Record("wing_missile", $"{(success ? "PASS_NATIVE_MOUNT_LAUNCH_UNLOAD" : "FAIL")};source={use.SourceKey};" +
                        $"caption={choice.mountName};physical_station={use.PhysicalStation};fitted={fitted};selected_mount={choice.jsonKey};" +
                        $"loaded_rounds={choice.ammo};launched_rounds={launchCount};visible_until_last={visibleUntilLast};" +
                        $"measured_shoes={shoeCount};support_beams={beamCount};" +
                        $"original_projectile_spawned={launched};spent_rack_retained={retainedAfterShot};" +
                        $"composite_hardware_retained={adapterRetained};unloaded_hidden={unloaded};unloaded={unloaded};cleaned={cleaned}");
                }
            }
            finally
            {
                if (IsUnownedReviewAircraft(fixture) && fixture.loadout != original) fixture.Networkloadout = original;
            }
            completed(menus && passed == cases.Length);
        }
    }
}
