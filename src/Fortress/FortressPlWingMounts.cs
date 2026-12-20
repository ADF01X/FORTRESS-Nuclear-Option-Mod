using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using BepInEx.Bootstrap;
using UnityEngine;

namespace DFB.Fortress
{
    /// <summary>Expose existing provider mounts without issuing new network definitions.</summary>
    internal static class FortressPlWingMounts
    {
        internal sealed class Provider
        {
            internal readonly string PluginId, Stem;
            internal readonly int MaximumExternalAmmo;

            internal Provider(string number, int maximumExternalAmmo)
            {
                PluginId = "com.pl" + number;
                Stem = "PL" + number + "_Mount";
                MaximumExternalAmmo = maximumExternalAmmo;
            }

            internal string ExternalKey(int count) => count == 1 ? Stem : $"{Stem}_x{count}";

            internal bool Owns(string key) => key == Stem || key?.StartsWith(Stem + "_", StringComparison.Ordinal) == true;
        }

        private const string CatalogPrefix = "DFB_WingRack_catalog_";
        private static readonly Provider[] Providers = {
            new Provider("10", 3), new Provider("15", 2), new Provider("16", 2), new Provider("17", 2)
        };

        internal static Provider[] InstalledProviders() => Providers
            .Where(provider => Chainloader.PluginInfos.ContainsKey(provider.PluginId)).ToArray();

        internal static bool IsProviderOption(string key)
        {
            if (key?.StartsWith(CatalogPrefix, StringComparison.Ordinal) == true) key = key.Substring(CatalogPrefix.Length);
            return Providers.Any(provider => provider.Owns(key));
        }

        internal static IEnumerator Observe(Encyclopedia catalog, Aircraft template)
        {
            var installed = InstalledProviders();
            if (installed.Length == 0) yield break;

            // This pack fills its lists and rebuilds its lookup tables on separate
            // scene callbacks. Wait for actual indexed objects, including when the
            // first mission is already loading. These updates only touch our options.
            var delay = new WaitForSecondsRealtime(.5f);
            Dictionary<(int Station, Provider Provider), WeaponMount> choices = null;
            WeaponMount[] previous = null;
            float nextInspection = 0f;
            while (template != null && AircraftRegistry.Definition?.unitPrefab == template.gameObject)
            {
                if (!CompositeWingRack.CatalogRegistrationFinished) { yield return delay; continue; }
                var indexed = installed.SelectMany(provider => Enumerable.Range(1, provider.MaximumExternalAmmo)
                    .Select(count => FindIndexed(catalog, provider.ExternalKey(count)))).ToArray();
                bool catalogChanged = previous == null || !indexed.SequenceEqual(previous);
                bool fittingChanged = false;
                if (catalogChanged || Time.realtimeSinceStartup >= nextInspection)
                {
                    previous = indexed;
                    nextInspection = Time.realtimeSinceStartup + 3f;
                    var measured = Choose(catalog, installed);
                    fittingChanged = choices == null || measured.Count != choices.Count || measured.Any(entry =>
                        !choices.TryGetValue(entry.Key, out var before) || before != entry.Value);
                    choices = measured;
                }

                bool menuChanged = Apply(template, installed, choices);
                if (catalogChanged || fittingChanged || menuChanged)
                {
                    foreach (var aircraft in UnityEngine.Object.FindObjectsOfType<Aircraft>())
                        if (aircraft != template && aircraft.definition == AircraftRegistry.Definition)
                            Apply(aircraft, installed, choices);
                    if (choices.Count > 0)
                        Plugin.Log.LogInfo("Fortress PL native wing mounts: " + string.Join("; ", choices
                            .GroupBy(entry => entry.Key.Provider.Stem)
                            .Select(group => group.Key + "=" + string.Join(",", group.Select(entry =>
                                $"{entry.Key.Station}:{entry.Value.jsonKey}x{entry.Value.ammo}")))));
                }
                yield return delay;
            }
        }

        internal static Dictionary<(int Station, Provider Provider), WeaponMount> Choose(Encyclopedia catalog, Provider[] installed)
        {
            var result = new Dictionary<(int, Provider), WeaponMount>();
            foreach (var provider in installed)
            {
                // The largest external package can differ across the two rack categories.
                var packages = Enumerable.Range(1, provider.MaximumExternalAmmo).Reverse()
                    .Select(count => (Count: count, Mount: FindIndexed(catalog, provider.ExternalKey(count))))
                    .Where(entry => Usable(entry.Mount, entry.Count)).Select(entry => entry.Mount).ToArray();
                var innerPackage = packages.FirstOrDefault(mount => PayloadRegistry.Fits(mount, bay: false, outer: false));
                var outerPackage = packages.FirstOrDefault(mount => PayloadRegistry.Fits(mount, bay: false, outer: true));
                for (int station = PayloadRegistry.FirstWingStation; station < PayloadRegistry.EighthBayStation; station++)
                {
                    bool outer = (station - PayloadRegistry.FirstWingStation) % 4 == 3;
                    var best = outer ? outerPackage : innerPackage;
                    if (best != null) result.Add((station, provider), best);
                }
            }
            return result;
        }

        private static WeaponMount FindIndexed(Encyclopedia catalog, string key)
        {
            if (Encyclopedia.WeaponLookup == null || !Encyclopedia.WeaponLookup.TryGetValue(key, out var mount) || mount == null)
                return null;
            int? index = ((INetworkDefinition)mount).LookupIndex;
            return index >= 0 && index < catalog.IndexLookup.Count && ReferenceEquals(catalog.IndexLookup[index.Value], mount)
                ? mount : null;
        }

        private static bool Usable(WeaponMount mount, int expectedCount)
        {
            if (mount?.prefab == null || mount.info?.weaponPrefab == null || !mount.IsAllowed(false) ||
                !mount.info.missile || mount.info.bomb || mount.info.nuclear || mount.info.effectiveness.antiAir <= 0f ||
                mount.missileBay || mount.Cargo || mount.Troops || mount.turret || mount.countermeasure ||
                mount.ammo != expectedCount) return false;

            var stores = mount.prefab.GetComponentsInChildren<MountedMissile>(true)
                .Where(store => store.enabled && EnabledBelowPrefabRoot(store.transform, mount.prefab.transform)).ToArray();
            return stores.Length == expectedCount && stores.All(store =>
                store.info?.weaponPrefab == mount.info.weaponPrefab);
        }

        private static bool EnabledBelowPrefabRoot(Transform part, Transform root)
        {
            for (; part != root; part = part.parent)
                if (!part.gameObject.activeSelf) return false;
            return true;
        }

        private static bool Apply(Aircraft aircraft, Provider[] installed,
            Dictionary<(int Station, Provider Provider), WeaponMount> choices)
        {
            var sets = aircraft.weaponManager?.hardpointSets;
            if (sets == null || sets.Length != PayloadRegistry.LoadoutSetCount) return false;
            bool changed = false;
            for (int station = PayloadRegistry.FirstWingStation; station < PayloadRegistry.EighthBayStation; station++)
            {
                var set = sets[PayloadRegistry.WingSetIndex(station)];
                if (set?.hardpoints?.Count != 1 || set.hardpoints[0].HardpointIndex != station || set.weaponOptions == null) continue;
                foreach (var provider in installed)
                {
                    if (!choices.TryGetValue((station, provider), out var best)) continue;
                    bool IsThisProvider(WeaponMount option)
                    {
                        string key = option?.jsonKey;
                        if (key?.StartsWith(CatalogPrefix, StringComparison.Ordinal) == true) key = key.Substring(CatalogPrefix.Length);
                        return provider.Owns(key);
                    }
                    var options = set.weaponOptions;
                    var first = options.FindIndex(IsThisProvider);
                    if (first >= 0 && options[first] == best && options.FindLastIndex(IsThisProvider) == first) continue;
                    options.RemoveAll(IsThisProvider);
                    options.Insert(first < 0 ? options.Count : first, best);
                    changed = true;
                }
            }
            return changed;
        }
    }
}
