using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using HarmonyLib;
using NuclearOption.SavedMission;
using UnityEngine;

namespace DFB.Fortress
{
    public sealed partial class RunwayProbe
    {
        private static readonly bool plWingReview = Array.IndexOf(Environment.GetCommandLineArgs(),
            "-fortress-pl-wing-review") >= 0;

        private IEnumerator ReviewPlWingMounts(Aircraft fixture)
        {
            var installed = FortressPlWingMounts.InstalledProviders();
            var spawnField = AccessTools.Field(typeof(Hardpoint), "spawnedPrefab");
            if (installed.Length == 0 || !IsUnownedReviewAircraft(fixture) || spawnField == null)
            {
                Record("pl_wing_review_result", "FAIL;offline fixture or installed provider unavailable");
                yield break;
            }

            var sets = fixture.weaponManager.hardpointSets;
            var original = fixture.loadout;
            var catalog = Encyclopedia.i;
            var deadline = Time.realtimeSinceStartup + 36f;
            int expectedMenuCount = installed.Length * PayloadRegistry.WingMountCount;
            var choices = FortressPlWingMounts.Choose(catalog, installed);
            bool HasMenuEntry((int Station, FortressPlWingMounts.Provider Provider) slot, WeaponMount mount)
            {
                var options = sets[PayloadRegistry.WingSetIndex(slot.Station)].weaponOptions;
                return options.Count(option => option != null && slot.Provider.Owns(option.jsonKey)) == 1 && options.Contains(mount);
            }

            while (IsUnownedReviewAircraft(fixture) && Time.realtimeSinceStartup < deadline &&
                (choices.Count != expectedMenuCount || !choices.All(entry => HasMenuEntry(entry.Key, entry.Value))))
            {
                yield return new WaitForSecondsRealtime(.4f);
                choices = FortressPlWingMounts.Choose(catalog, installed);
            }
            int menuCount = choices.Count(entry => HasMenuEntry(entry.Key, entry.Value));
            var filtered = new List<WeaponMount>();
            bool AcceptedByNativeMenu(int physicalStation, WeaponMount mount)
            {
                var set = sets[PayloadRegistry.WingSetIndex(physicalStation)];
                WeaponChecker.GetAvailableWeaponsNonAlloc(null, set, plan.Airbase, fixture.NetworkHQ,
                    allowEmpty: false, filtered);
                return filtered.Contains(mount);
            }

            var nativeBlocked = choices.Where(entry => !AcceptedByNativeMenu(entry.Key.Station, entry.Value)).ToArray();
            bool correctMaxima = choices.Count == expectedMenuCount && choices.All(entry =>
                entry.Value.ammo == entry.Key.Provider.MaximumExternalAmmo);
            bool menus = menuCount == expectedMenuCount && correctMaxima && nativeBlocked.Length == 0;
            Record("pl_wing_menus", $"{(menus ? "PASS_NATIVE_MAXIMUM_PER_STATION" : "FAIL")};" +
                $"providers={string.Join(",", installed.Select(provider => provider.PluginId))};" +
                $"matched={menuCount};expected={expectedMenuCount};provider_maximum_counts={correctMaxima};" +
                $"accepted_by_native_hq_and_airbase={choices.Count - nativeBlocked.Length};" +
                $"native_blocked={string.Join(",", nativeBlocked.Select(entry => $"{entry.Key.Station}:{entry.Value.jsonKey}"))}");

            int passed = 0;
            // Exercise a right inner socket and a left outer socket, with each
            // provider's largest option. Keep the stock bay and battery loaded as-is.
            var samples = new[] { PayloadRegistry.FirstWingStation, PayloadRegistry.EighthBayStation - 1 };
            var installedRacks = fixture.GetComponentsInChildren<Transform>(true).ToLookup(gameObject => gameObject.name);
            try
            {
                foreach (var provider in installed)
                foreach (int physicalStation in samples)
                {
                    if (!IsUnownedReviewAircraft(fixture) || fixture.disabled) break;
                    if (!choices.TryGetValue((physicalStation, provider), out var choice))
                    {
                        Record("pl_wing_native_mount", $"FAIL;provider={provider.PluginId};station={physicalStation};no selectable external package");
                        continue;
                    }

                    int slot = PayloadRegistry.WingSetIndex(physicalStation);
                    var set = sets[slot];
                    var hardpoint = set.hardpoints.Single();
                    var rackNode = AircraftRegistry.Model.Nodes.Single(node => node.Kind == 18 &&
                        Mathf.RoundToInt(node.Parameter) == physicalStation);
                    var rack = installedRacks[rackNode.Name].Single();
                    var loaded = original.Clone();
                    if (loaded.mounts[slot].WeaponMount != null || !HasMenuEntry((physicalStation, provider), choice) ||
                        !AcceptedByNativeMenu(physicalStation, choice))
                    {
                        Record("pl_wing_native_mount", $"FAIL;provider={provider.PluginId};station={physicalStation};socket not empty, menu not ready or native HQ restrictions");
                        continue;
                    }
                    loaded.SetWeapon(slot, choice);
                    fixture.Networkloadout = loaded;
                    yield return new WaitForEndOfFrame();
                    yield return new WaitForEndOfFrame();
                    if (!IsUnownedReviewAircraft(fixture)) break;

                    var spawned = spawnField.GetValue(hardpoint) as GameObject;
                    var stores = spawned == null ? Array.Empty<MountedMissile>() : spawned.GetComponentsInChildren<MountedMissile>(false);
                    var bank = fixture.weaponStations.SingleOrDefault(station => station.WeaponInfo == choice.info);
                    int liveRounds = stores.Sum(store => store.GetAmmoLoaded());
                    bool packageInstalled = set.mount.WeaponMount == choice && fixture.Networkloadout.mounts[slot].WeaponMount == choice &&
                        spawned != null && spawned.activeInHierarchy && spawned.transform.parent == hardpoint.transform &&
                        rack.gameObject.activeInHierarchy && stores.Length == choice.ammo && liveRounds == choice.ammo &&
                        bank != null && bank.Ammo == choice.ammo && stores.All(store => bank.Weapons.Contains(store) &&
                            store.info.weaponPrefab == choice.info.weaponPrefab);

                    fixture.Networkloadout = original;
                    yield return new WaitForEndOfFrame();
                    yield return new WaitForEndOfFrame();
                    bool unloaded = IsUnownedReviewAircraft(fixture) && set.mount.WeaponMount == null &&
                        spawnField.GetValue(hardpoint) == null && !rack.gameObject.activeSelf &&
                        !fixture.weaponStations.Any(station => station.WeaponInfo == choice.info);
                    bool success = packageInstalled && unloaded;
                    if (success) passed++;
                    Record("pl_wing_native_mount", $"{(success ? "PASS_MOUNTED_AND_UNLOADED" : "FAIL")};" +
                        $"provider={provider.PluginId};station={physicalStation};key={choice.jsonKey};" +
                        $"native_ammo={choice.ammo};actual_objects={stores.Length};loaded_ammo={liveRounds};" +
                        $"mounted={packageInstalled};unloaded={unloaded}");
                }
            }
            finally
            {
                if (IsUnownedReviewAircraft(fixture) && fixture.loadout != original) fixture.Networkloadout = original;
            }

            int expected = installed.Length * samples.Length;
            Record("pl_wing_review_result", $"{(menus && passed == expected ? "PASS_NATIVE_PL_WING_PACKAGES" : "FAIL")};" +
                $"menu_matches={menuCount}/{expectedMenuCount};native_attach_unload={passed}/{expected};weapons_fired=0");
        }
    }
}
