using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using BepInEx.Bootstrap;
using NuclearOption.Networking;
using UnityEngine;

namespace DFB.Fortress
{
    /// <summary>Composite racks for stock and installed game missile packages.</summary>
    internal static class CompositeWingRack
    {
        private const string KeyPrefix = "DFB_WingRack_";
        internal const string Agm111SourceKey = "Aryx_FastAShM1_Single";
        private const string FourAgmSourceKey = "Aryx_FastAShM1_internal_4x";
        private const string FourAamSourceKey = "F15EX_CFT_AAM2_x2";
        private const string BlueprinterId = "com.nikkorap.blueprinter";
        private const string ConfigurationFilename = "CompositeWingRack.json";
        private const float FixtureTopM = 0.06f;
        private const float FixtureBottomM = -0.18f;
        private const float ShoeOverlapM = .006f;
        private static Encyclopedia scheduledCatalog;
        private static WingOptionAudit[] selectedWingMenus = Array.Empty<WingOptionAudit>();
        internal static bool CatalogRegistrationFinished { get; private set; }
        internal static string CatalogRegistrationFailure { get; private set; }

        [Serializable]
        private sealed class Configuration
        {
            public bool enabled = true;
            public bool catalogMissiles = true;
            public float registrationWindowSeconds = 60f;
            public string[] aryxPackMounts = Array.Empty<string>();
            public Profile[] profiles = Array.Empty<Profile>();
        }

        [Serializable]
        private sealed class Profile
        {
            public bool enabled = false;
            public string id = string.Empty;
            public string sourceKey = string.Empty;
            public int[] stations = Array.Empty<int>();
            public int copies = 1;
            public bool reuseProviderMount = false;
            public bool allowOuterStation = false;
            internal bool providerPackage;
            public float railSpacingM = 0f;
            public float additionalDropM = 0f;
            public float rackEmptyMassKg = 0f;
            public float rackEmptyCost = 0f;
            public float rackEmptyDrag = 0f;
            public float rackEmptyRcs = 0f;
        }

        [Serializable]
        private sealed class ProviderMountAudit
        {
            public string source, caption, family, status;
            public bool compatible, centralBay, eventOnly, sourceEventOnly;
            public WeaponMount wingOption;
        }

        [Serializable]
        private sealed class ProviderAudit
        {
            public int expectedMounts, installedMounts, compatibleMounts, selectableMounts, wingSelectableMounts,
                knownFamilies, selectableFamilies, normalSelectableFamilies;
            public string[] unavailableFamilies, eventOnlyFamilies, mountResults;
            public WingOptionAudit[] wingMenus;
        }

        [Serializable]
        private sealed class WingChoiceAudit
        {
            public string family, mount, source;
            public int ammo, maximumAmmo, availableVariants;
            public bool ordinary, external, externalTieAvailable;
        }

        [Serializable]
        private sealed class WingOptionAudit
        {
            public int station, compatibleOptions, uniqueFamilies, duplicateFamilies, nonMaximumChoices, externalTieMisses;
            public bool emptyOptionRetained;
            public WingChoiceAudit[] choices;
        }

        internal static void Schedule(MonoBehaviour runner, Encyclopedia catalog, AircraftDefinition definition)
        {
            if (definition == null || scheduledCatalog == catalog) return;
            scheduledCatalog = catalog;
            selectedWingMenus = Array.Empty<WingOptionAudit>();
            CatalogRegistrationFinished = false;
            CatalogRegistrationFailure = null;
            try
            {
                var (configuration, profiles, source) = LoadConfiguration();
                if (!configuration.enabled || !configuration.catalogMissiles && profiles.Length == 0)
                {
                    CatalogRegistrationFinished = true;
                    Plugin.Log.LogInfo($"Fortress wing racks disabled by {source}.");
                    return;
                }

                var aircraft = definition.unitPrefab.GetComponent<Aircraft>();
                if (aircraft == null || aircraft.transform.parent == null)
                    throw new InvalidOperationException("Fortress aircraft template hierarchy is unavailable.");
                Plugin.Log.LogInfo($"Fortress wing racks using {source}; waiting for the native catalog; " +
                    $"configured Aryx mounts={configuration.aryxPackMounts?.Length ?? 0}.");
                runner.StartCoroutine(RegisterWhenReady(catalog, aircraft, configuration.catalogMissiles,
                    configuration.aryxPackMounts ?? Array.Empty<string>(), profiles,
                    ClampRegistrationWindow(configuration.registrationWindowSeconds)));
                if (configuration.catalogMissiles) runner.StartCoroutine(FortressPlWingMounts.Observe(catalog, aircraft));
            }
            catch (Exception exception)
            {
                CatalogRegistrationFailure = exception.Message;
                CatalogRegistrationFinished = true;
                Plugin.Log.LogWarning("Optional composite rack configuration skipped: " + exception.Message);
            }
        }

        private static (Configuration Config, Profile[] Profiles, string Source) LoadConfiguration()
        {
            string overridePath = Path.Combine(Plugin.DirectoryPath, "Assets", ConfigurationFilename);
            if (File.Exists(overridePath))
            {
                try { return ParseConfiguration(File.ReadAllText(overridePath), $"optional override {overridePath}"); }
                catch (Exception error) when (error is IOException || error is InvalidDataException ||
                    error is UnauthorizedAccessException || error is ArgumentException)
                {
                    Plugin.Log.LogWarning($"Fortress wing rack override at {overridePath} is invalid; using the embedded defaults. {error.Message}");
                }
            }

            using var stream = FortressEmbeddedAssets.Open(ConfigurationFilename);
            using var reader = new StreamReader(stream);
            return ParseConfiguration(reader.ReadToEnd(), $"embedded {ConfigurationFilename}");
        }

        private static (Configuration Config, Profile[] Profiles, string Source) ParseConfiguration(string json, string source)
        {
            var config = JsonUtility.FromJson<Configuration>(json)
                ?? throw new InvalidDataException($"No rack settings were found in {source}.");
            if (!config.enabled) return (config, Array.Empty<Profile>(), source);
            var profiles = (config.profiles ?? Array.Empty<Profile>()).Where(profile => profile?.enabled == true).ToArray();
            foreach (var profile in profiles) CheckProfile(profile);
            if (profiles.Select(profile => profile.id).Distinct(StringComparer.Ordinal).Count() != profiles.Length)
                throw new InvalidDataException("Composite rack profile IDs must be unique.");
            return (config, profiles, source);
        }

        private static void CheckProfile(Profile profile)
        {
            if (string.IsNullOrWhiteSpace(profile.id) || profile.id.Length > 36 ||
                profile.id.Any(c => !(c >= 'a' && c <= 'z' || c >= '0' && c <= '9' || c == '_')))
                throw new InvalidDataException("Rack profile id must use lower-case ASCII, digits or underscore.");
            if (string.IsNullOrWhiteSpace(profile.sourceKey) || profile.sourceKey.StartsWith(KeyPrefix, StringComparison.Ordinal))
                throw new InvalidDataException("Rack profile must name a provider mount: " + profile.id);
            if (profile.stations == null || profile.stations.Length == 0 || profile.stations.Any(i => PayloadRegistry.WingSetIndex(i) < 0))
                throw new InvalidDataException("Rack stations must use wing indices 7 to 14: " + profile.id);
            if (profile.copies < 1 || profile.copies > 4)
                throw new InvalidDataException("Rack copies must be 1 to 4: " + profile.id);
            if (profile.reuseProviderMount && (profile.copies != 1 || profile.railSpacingM != 0f ||
                profile.additionalDropM != 0f || profile.rackEmptyMassKg != 0f || profile.rackEmptyCost != 0f ||
                profile.rackEmptyDrag != 0f || profile.rackEmptyRcs != 0f))
                throw new InvalidDataException("A reused provider mount retains its original geometry and values: " + profile.id);
            if (!ValidNumber(profile.railSpacingM, 4.5f) || !ValidNumber(profile.additionalDropM, 2f) ||
                !ValidNumber(profile.rackEmptyMassKg, 5000f) || !ValidNumber(profile.rackEmptyCost, 1000f) ||
                !ValidNumber(profile.rackEmptyDrag, 100f) || !ValidNumber(profile.rackEmptyRcs, 100f))
                throw new InvalidDataException("Rack dimensions and game values must be finite and in range: " + profile.id);
        }

        private static bool ValidNumber(float value, float maximum) => value >= 0f && value <= maximum;

        private static float ClampRegistrationWindow(float value) => ValidNumber(value, 120f) ? Mathf.Max(45f, value) : 60f;

        private static IEnumerator RegisterWhenReady(Encyclopedia catalog, Aircraft aircraft, bool catalogMissiles,
            string[] aryxPackMounts, Profile[] profiles, float waitSeconds)
        {
            // Give other Encyclopedia.AfterLoad postfixes a frame to finish.
            // Blueprinter may then register bundle content over several frames.
            yield return null;
            var deadline = Time.realtimeSinceStartup + waitSeconds;
            // Blueprinter temporarily starts a server to resolve native assets before its catalog is ready.
            while (Time.realtimeSinceStartup < deadline && !BlueprinterSettled())
                yield return new WaitForSecondsRealtime(.2f);
            if (!BlueprinterSettled())
                Plugin.Log.LogWarning("Fortress wing rack wait reached the startup deadline; using the current native catalog.");
            yield return null;
            if (SessionActive())
            {
                CatalogRegistrationFailure = "A live game session began before the aircraft catalog settled.";
                CatalogRegistrationFinished = true;
                Plugin.Log.LogWarning("Fortress wing rack registration: " + CatalogRegistrationFailure);
                yield break;
            }
            try
            {
                var sets = aircraft.weaponManager.hardpointSets;
                var configured = new HashSet<string>(aryxPackMounts.Where(key => !string.IsNullOrEmpty(key)), StringComparer.Ordinal);
                configured.Add(Agm111SourceKey);
                var providers = RegisterAryxMounts(catalog, sets, aircraft.transform.parent, configured);
                if (catalogMissiles) RegisterCatalogMissiles(catalog, sets, aircraft.transform.parent, configured);
                foreach (var profile in profiles.OrderBy(profile => profile.id, StringComparer.Ordinal))
                {
                    try { Register(catalog, sets, aircraft.transform.parent, profile); }
                    catch (Exception e) { Plugin.Log.LogWarning($"Optional rack '{profile.id}' skipped: {e.Message}"); }
                }
                var namedSources = profiles.ToDictionary(profile => KeyPrefix + profile.id, profile => profile.sourceKey,
                    StringComparer.Ordinal);
                selectedWingMenus = KeepLargestWingOptions(AircraftRegistry.Definition, sets, namedSources);
                WriteCoverage(providers, sets, selectedWingMenus);
            }
            catch (Exception exception)
            {
                CatalogRegistrationFailure = exception.Message;
                Plugin.Log.LogError("Fortress wing rack registration: " + exception);
            }
            finally { CatalogRegistrationFinished = true; }
        }

        private static bool SessionActive()
        {
            // i loads a singleton. Look only at managers the game has already loaded.
            return Resources.FindObjectsOfTypeAll<NetworkManagerNuclearOption>()
                .Any(manager => manager != null && (manager.Server?.Active == true || manager.Client?.Active == true));
        }

        private static bool BlueprinterSettled()
        {
            if (!Chainloader.PluginInfos.TryGetValue(BlueprinterId, out var plugin) || plugin.Instance == null) return true;
            var api = plugin.Instance.GetType().Assembly.GetType("Blueprinter.Api");
            var state = api?.GetProperty("CurrentState")?.GetValue(null)?.ToString();
            return state == null || state == "Ready" || state == "Failed";
        }

        private static WeaponMount Source(Encyclopedia catalog, string key)
        {
            if (string.IsNullOrEmpty(key) || Encyclopedia.WeaponLookup == null ||
                !Encyclopedia.WeaponLookup.TryGetValue(key, out var source) || source == null)
                return null;
            int? index = ((INetworkDefinition)source).LookupIndex;
            return index >= 0 && index < catalog.IndexLookup.Count && ReferenceEquals(catalog.IndexLookup[index.Value], source)
                ? source : null;
        }

        internal static bool IsComposite(WeaponMount mount) => mount != null &&
            mount.jsonKey?.StartsWith(KeyPrefix, StringComparison.Ordinal) == true;

        internal static bool IsRequestedAgm(WeaponMount mount) => mount?.info != null &&
            new[] { mount.jsonKey, mount.mountName, mount.info.name, mount.info.weaponName, mount.info.shortName }
                .Any(name => name != null && new string(name.Where(char.IsLetterOrDigit).ToArray())
                    .IndexOf("AGM111", StringComparison.OrdinalIgnoreCase) >= 0);

        private static bool IsSunfall(WeaponMount mount) => mount.jsonKey == "Aryx_Hypersonic1_Nuke_Single" ||
            mount.jsonKey == "Aryx_Hypersonic1_Nuke_Single_Internal";

        private static ProviderMountAudit[] RegisterAryxMounts(Encyclopedia catalog, HardpointSet[] sets, Transform parent, IEnumerable<string> keys)
        {
            var wingStations = Enumerable.Range(PayloadRegistry.FirstWingStation, PayloadRegistry.WingMountCount).ToArray();
            var audit = new List<ProviderMountAudit>();
            foreach (string key in keys.OrderBy(key => key, StringComparer.Ordinal))
            {
                var mount = Source(catalog, key);
                bool sourceEventOnly = mount != null && mount.IsAllowed(true) && !mount.IsAllowed(false);
                var entry = new ProviderMountAudit { source = key, caption = mount?.mountName, eventOnly = sourceEventOnly,
                    sourceEventOnly = sourceEventOnly,
                    family = mount?.info?.weaponPrefab != null ? mount.info.weaponPrefab.name : mount?.info?.name };
                audit.Add(entry);
                if (mount == null || mount.prefab == null || !mount.IsAllowed(true))
                {
                    entry.status = "missing_or_disabled";
                    Plugin.Log.LogInfo($"Fortress Aryx mount: source={key};status=missing_or_disabled.");
                    continue;
                }
                var stores = mount.prefab.GetComponentsInChildren<MountedMissile>(true)
                    .Where(store => IsEnabledBelowRoot(store, mount.prefab.transform)).ToArray();
                bool internalVariant = key.IndexOf("internal", StringComparison.OrdinalIgnoreCase) >= 0;
                bool bay = internalVariant && mount.ammo == 1 && stores.Length == 1 && PayloadRegistry.Fits(mount, bay: true, outer: false);
                if (bay) sets[0].weaponOptions.Add(mount);
                var profile = new Profile { id = "catalog_" + key, sourceKey = key, stations = wingStations,
                    allowOuterStation = true, providerPackage = true };
                string status;
                try
                {
                    if (stores.Length > 0 && !mount.missileBay && !mount.colorable && !mount.turret &&
                        mount.prefab.GetComponentsInChildren<Weapon>(true).All(weapon => weapon is MountedMissile))
                    {
                        var adapter = Register(catalog, sets, parent, profile);
                        entry.eventOnly = !adapter.IsAllowed(false);
                        entry.wingOption = adapter;
                        status = "composite:" + adapter.jsonKey;
                    }
                    else
                    {
                        // Native tanks, guns and pods depend on root components or scripts on the installed prefab.
                        var wings = FittingStations(sets, profile, mount);
                        if (mount.missileBay)
                            throw new InvalidOperationException("Host rotary weapons bay and enclosing door sequence required.");
                        if (wings.Length == 0) throw new InvalidOperationException("Provider pod exceeds the available wing envelope.");
                        foreach (int index in wings) sets[index].weaponOptions.Add(mount);
                        entry.wingOption = mount;
                        status = "native_pod:" + string.Join(",", wings);
                    }
                }
                catch (Exception exception) { status = "wing_unavailable:" + exception.Message; }
                entry.centralBay = bay;
                entry.status = status;
                entry.compatible = bay || entry.wingOption != null;
                Plugin.Log.LogInfo($"Fortress Aryx mount: source={key};caption={mount.mountName};bay={bay};" +
                    $"source_event_only={sourceEventOnly};event_only={entry.eventOnly};status={status}.");
            }
            return audit.ToArray();
        }

        private static void WriteCoverage(ProviderMountAudit[] audit, HardpointSet[] sets, WingOptionAudit[] menus)
        {
            var offered = sets.Skip(1).Take(PayloadRegistry.WingMountCount)
                .SelectMany(set => set.weaponOptions).Where(mount => mount != null).ToHashSet();
            bool OnWing(ProviderMountAudit mount) => mount.wingOption != null && offered.Contains(mount.wingOption);
            bool Available(ProviderMountAudit mount) => mount.centralBay || OnWing(mount);
            bool Normal(ProviderMountAudit mount) => (mount.centralBay && !mount.sourceEventOnly) ||
                (OnWing(mount) && !mount.eventOnly);
            var families = audit.Where(mount => !string.IsNullOrEmpty(mount.family)).GroupBy(mount => mount.family).ToArray();
            var report = new ProviderAudit { expectedMounts = audit.Length,
                installedMounts = audit.Count(mount => mount.status != "missing_or_disabled"),
                compatibleMounts = audit.Count(mount => mount.compatible),
                selectableMounts = audit.Count(Available), wingSelectableMounts = audit.Count(OnWing), knownFamilies = families.Length,
                selectableFamilies = families.Count(group => group.Any(Available)),
                normalSelectableFamilies = families.Count(group => group.Any(Normal)),
                unavailableFamilies = families.Where(group => !group.Any(Available))
                    .Select(group => group.Key).ToArray(),
                eventOnlyFamilies = families.Where(group => group.Any(Available) && !group.Any(Normal)).Select(group => group.Key).ToArray(),
                wingMenus = menus,
                mountResults = audit.Select(mount => $"{mount.source};{mount.caption};family={mount.family};" +
                    $"bay={mount.centralBay};wing_menu={OnWing(mount)};event_only={mount.eventOnly};status={mount.status}").ToArray() };
            Plugin.Log.LogInfo($"Fortress Aryx coverage: selectable_mounts={report.selectableMounts}/{report.installedMounts};" +
                $"compatible_mounts={report.compatibleMounts};wing_menu_mounts={report.wingSelectableMounts};" +
                $"expected_mounts={report.expectedMounts};selectable_families={report.selectableFamilies}/{report.knownFamilies};" +
                $"without_event_content={report.normalSelectableFamilies};" +
                $"unavailable_families={string.Join(",", report.unavailableFamilies)};" +
                $"event_only_families={string.Join(",", report.eventOnlyFamilies)}.");
            try
            {
                File.WriteAllText(Path.Combine(Plugin.DirectoryPath, "aryx-mount-coverage.json"), JsonUtility.ToJson(report, true));
            }
            catch (IOException exception) { Plugin.Log.LogWarning("Could not record Aryx mount coverage: " + exception.Message); }
        }

        private static void RegisterCatalogMissiles(Encyclopedia catalog,
            HardpointSet[] sets, Transform templateParent, HashSet<string> configured)
        {
            var wingStations = Enumerable.Range(PayloadRegistry.FirstWingStation, PayloadRegistry.WingMountCount).ToArray();
            var known = new HashSet<WeaponMount>(sets.Skip(1).Take(PayloadRegistry.WingMountCount)
                .SelectMany(set => set.weaponOptions).Where(mount => mount != null));
            var sources = catalog.weaponMounts.Where(mount => mount != null && !IsComposite(mount) && !configured.Contains(mount.jsonKey) &&
                    mount.info?.missile == true && !mount.info.bomb && !mount.info.nuclear && mount.ammo >= 1 && mount.ammo <= 4 &&
                    ReferenceEquals(mount, Source(catalog, mount.jsonKey)) && SupportedSource(mount) &&
                    mount.prefab.GetComponentsInChildren<MountedMissile>(true).Count(store =>
                        IsEnabledBelowRoot(store, mount.prefab.transform) && store.info == mount.info) == mount.ammo)
                .Select(mount => (Mount: mount, Bounds: PayloadRegistry.Measure(mount)))
                .Where(candidate => candidate.Bounds.HasValue && PayloadRegistry.Fits(candidate.Mount, bay: false, outer: false))
                .OrderByDescending(candidate => candidate.Mount.jsonKey == "AAM2_single" || known.Contains(candidate.Mount))
                .ThenBy(candidate => candidate.Bounds.Value.size.sqrMagnitude)
                .ThenBy(candidate => candidate.Mount.jsonKey, StringComparer.Ordinal)
                .ToArray();

            int choices = 0;
            foreach (var family in sources.GroupBy(candidate => (candidate.Mount.info.weaponPrefab, candidate.Mount.ammo)))
            {
                var source = family.First().Mount;
                string id = "catalog_" + source.jsonKey;
                var profile = new Profile { id = id, sourceKey = source.jsonKey, stations = wingStations, allowOuterStation = true };
                try
                {
                    var adapter = Register(catalog, sets, templateParent, profile);
                    if (adapter == null) continue;
                    choices++;
                }
                catch (Exception exception)
                {
                    if (IsRequestedAgm(source)) Plugin.Log.LogWarning($"Fortress AGM-111 rack was unavailable: {exception.Message}");
                }
            }
            var agmEntries = catalog.weaponMounts.Where(IsRequestedAgm).Select(mount => mount.jsonKey).Distinct().ToArray();
            Plugin.Log.LogInfo($"Fortress fitted missile catalog: other_choices={choices};" +
                $"AGM111_catalog_entries={string.Join(",", agmEntries)};" +
                $"options_by_wing={string.Join(",", wingStations.Select(station => sets[PayloadRegistry.WingSetIndex(station)].weaponOptions.Count))}.");
        }

        internal static UnityEngine.Object Family(WeaponMount mount) =>
            (UnityEngine.Object)mount.info?.weaponPrefab ?? (UnityEngine.Object)mount.info ?? mount;

        private static string OriginKey(WeaponMount mount, Dictionary<string, string> namedSources)
        {
            if (namedSources.TryGetValue(mount.jsonKey, out var source)) return source;
            const string prefix = KeyPrefix + "catalog_";
            return mount.jsonKey.StartsWith(prefix, StringComparison.Ordinal) ? mount.jsonKey.Substring(prefix.Length) : mount.jsonKey;
        }

        private static WingOptionAudit[] KeepLargestWingOptions(AircraftDefinition definition, HardpointSet[] sets,
            Dictionary<string, string> namedSources)
        {
            var loadouts = FortressLoadouts.Presets(definition.aircraftParameters).ToArray();
            var menus = new List<WingOptionAudit>();
            for (int index = 1; index < PayloadRegistry.PayloadSetCount; index++)
            {
                var options = sets[index].weaponOptions;
                var candidates = options.Where(mount => mount != null && mount.IsAllowed(true)).Distinct().ToArray();
                bool External(WeaponMount mount) => OriginKey(mount, namedSources)
                    .IndexOf("internal", StringComparison.OrdinalIgnoreCase) < 0;
                var choices = new List<WingChoiceAudit>();
                var kept = new Dictionary<UnityEngine.Object, WeaponMount>();
                foreach (var variants in candidates.GroupBy(Family))
                {
                    bool ordinary = variants.Any(mount => mount.IsAllowed(false));
                    var usable = variants.Where(mount => !ordinary || mount.IsAllowed(false)).ToArray();
                    int maximum = usable.Max(mount => mount.ammo);
                    var choice = usable.Where(mount => mount.ammo == maximum)
                        .OrderByDescending(External).ThenByDescending(IsComposite)
                        .ThenBy(mount => OriginKey(mount, namedSources), StringComparer.Ordinal)
                        .ThenBy(mount => mount.jsonKey, StringComparer.Ordinal).First();
                    kept.Add(variants.Key, choice);
                    choices.Add(new WingChoiceAudit { family = variants.Key.name, mount = choice.jsonKey,
                        source = OriginKey(choice, namedSources), ammo = choice.ammo, maximumAmmo = maximum,
                        availableVariants = usable.Length, ordinary = ordinary, external = External(choice),
                        externalTieAvailable = usable.Any(mount => mount.ammo == maximum && External(mount)) });
                }
                foreach (var loadout in loadouts)
                {
                    var original = loadout.mounts[index].WeaponMount;
                    if (original != null && kept.TryGetValue(Family(original), out var replacement))
                        loadout.SetWeapon(index, replacement);
                }
                options.Clear();
                options.Add(null);
                options.AddRange(kept.Values);
                menus.Add(new WingOptionAudit { station = sets[index].hardpoints.Single().HardpointIndex,
                    compatibleOptions = candidates.Length, uniqueFamilies = kept.Count, emptyOptionRetained = options[0] == null,
                    duplicateFamilies = options.Count - 1 - options.Skip(1).Select(Family).Distinct().Count(),
                    nonMaximumChoices = choices.Count(choice => choice.ammo != choice.maximumAmmo),
                    externalTieMisses = choices.Count(choice => choice.externalTieAvailable && !choice.external),
                    choices = choices.ToArray() });
            }
            return menus.ToArray();
        }

        internal static bool ValidateWingMenus(HardpointSet[] sets, out string evidence)
        {
            int observed = 0, mismatches = 0, duplicates = 0;
            foreach (var menu in selectedWingMenus)
            {
                var set = sets[PayloadRegistry.WingSetIndex(menu.station)];
                var rows = set.weaponOptions.Where(mount => mount != null && !FortressPlWingMounts.IsProviderOption(mount.jsonKey)).ToArray();
                var expected = menu.choices.Where(choice => !FortressPlWingMounts.IsProviderOption(choice.mount)).ToArray();
                observed++;
                duplicates += rows.Length - rows.Select(Family).Distinct().Count();
                var values = rows.Select(mount => (mount.jsonKey, mount.ammo)).ToHashSet();
                if (set.hardpoints.Single().HardpointIndex != menu.station || set.weaponOptions.Count(mount => mount == null) != 1 ||
                    values.Count != expected.Length || !expected.All(choice => values.Contains((choice.mount, choice.maximumAmmo))))
                    mismatches++;
            }
            evidence = $"stations={observed};duplicate_families={duplicates};non_maximum_or_missing={mismatches};" +
                $"valid_counts={string.Join(",", selectedWingMenus.Select(menu => menu.uniqueFamilies))}";
            return observed == PayloadRegistry.WingMountCount && mismatches == 0 && duplicates == 0;
        }

        private static WeaponMount Register(Encyclopedia catalog, HardpointSet[] sets, Transform templateParent, Profile profile)
        {
            string key = KeyPrefix + profile.id;
            var source = Source(catalog, profile.sourceKey);
            if (source == null)
                throw new InvalidOperationException($"Provider mount '{profile.sourceKey}' was not registered during startup.");
            if (Encyclopedia.WeaponLookup.TryGetValue(key, out var registered)) return registered;
            if (!SupportedSource(source, profile.providerPackage))
                throw new InvalidOperationException("Provider mount is not an enabled, independent external store.");

            if (profile.reuseProviderMount)
            {
                var providerTargets = FittingStations(sets, profile, source);
                if (providerTargets.Length == 0)
                    throw new InvalidOperationException("Provider package does not fit the requested stations.");
                foreach (int index in providerTargets)
                    if (!sets[index].weaponOptions.Contains(source)) sets[index].weaponOptions.Add(source);
                Plugin.Log.LogInfo($"Optional rack profile {profile.id}: reused original {source.jsonKey}, " +
                    $"stations={string.Join(",", providerTargets)}.");
                return source;
            }

            var measured = PayloadRegistry.Measure(source);
            if (!measured.HasValue) throw new InvalidOperationException("Provider mount has no measurable mesh envelope.");
            var bounds = measured.Value;
            int sourceCount = source.prefab.GetComponentsInChildren<MountedMissile>(true)
                .Count(mounted => IsEnabledBelowRoot(mounted, source.prefab.transform));
            if (sourceCount == 0 || sourceCount != source.ammo || profile.copies > 1 && sourceCount != 1)
                throw new InvalidOperationException("Use one donor package, or duplicate a donor that has exactly one active store.");

            float minimumSpacing = bounds.size.x + .12f;
            float spacing = profile.railSpacingM == 0f ? minimumSpacing : profile.railSpacingM;
            if (profile.copies > 1 && spacing < minimumSpacing)
                throw new InvalidOperationException($"Rail spacing {spacing:0.00} m overlaps the provider package.");
            float storeTop = FixtureBottomM - .02f - profile.additionalDropM;
            var container = new GameObject(key + "_Template");
            container.transform.SetParent(templateParent, false);
            WeaponMount adapter = null;
            try
            {
                for (int lane = 0; lane < profile.copies; lane++)
                {
                    float x = (lane - (profile.copies - 1) * .5f) * spacing - bounds.center.x;
                    var module = UnityEngine.Object.Instantiate(source.prefab, container.transform, false);
                    module.name = $"SourceLane_{lane + 1:D2}";
                    module.transform.localPosition = new Vector3(x, storeTop - bounds.max.y, -bounds.center.z);
                    module.transform.localRotation = Quaternion.identity;
                    module.transform.localScale = Vector3.one;
                    module.SetActive(true);
                }
                if (!TryAddMeasuredFixture(container.transform, source.jsonKey, out string fixtureEvidence))
                    AddFixture(container.transform, profile.copies, spacing, bounds.size.x, storeTop);
                container.AddComponent<FortressCompositeRackVisual>().Configure();

                adapter = UnityEngine.Object.Instantiate(source);
                // Native HQ restrictions compare the mount's Unity asset name, separate from the unique JSON key.
                adapter.name = source.name;
                adapter.jsonKey = key;
                adapter.mountName = $"{source.info.weaponName} x{sourceCount * profile.copies} [DFB rack]";
                adapter.prefab = container;
                adapter.ammo = sourceCount * profile.copies;
                adapter.emptyMass = source.emptyMass * profile.copies + profile.rackEmptyMassKg;
                adapter.mass = adapter.emptyMass + adapter.ammo * source.info.massPerRound;
                adapter.emptyCost = source.emptyCost * profile.copies + profile.rackEmptyCost;
                adapter.emptyDrag = source.emptyDrag * profile.copies + profile.rackEmptyDrag;
                adapter.drag = source.drag * profile.copies + profile.rackEmptyDrag;
                adapter.emptyRCS = source.emptyRCS * profile.copies + profile.rackEmptyRcs;
                adapter.RCS = source.RCS * profile.copies + profile.rackEmptyRcs;
                adapter.missileBay = false;
                adapter.colorable = false;
                adapter.dontAutomaticallyAddToEncyclopedia = true;
                // The Fortress Sunfall adapter can be selected in regular missions with native tactical nuclear eligibility.
                if (profile.providerPackage && IsSunfall(source)) NativeBattery.Set(adapter, "isEventContent", false);

                var targets = FittingStations(sets, profile, adapter);
                if (targets.Length == 0) throw new InvalidOperationException("Composite envelope or store category does not fit the requested stations.");

                ((INetworkDefinition)adapter).LookupIndex = catalog.IndexLookup.Count;
                catalog.IndexLookup.Add(adapter);
                catalog.weaponMounts.Add(adapter);
                Encyclopedia.WeaponLookup.Add(key, adapter);
                foreach (int index in targets) sets[index].weaponOptions.Add(adapter);
                Plugin.Log.LogInfo($"Optional rack {key}: source={source.jsonKey}, stations={string.Join(",", targets)}, mounted pieces={adapter.ammo};{fixtureEvidence}.");
                return adapter;
            }
            catch
            {
                if (adapter != null)
                {
                    foreach (var set in sets) set?.weaponOptions?.Remove(adapter);
                    if (Encyclopedia.WeaponLookup.TryGetValue(key, out var existing) && ReferenceEquals(adapter, existing))
                        Encyclopedia.WeaponLookup.Remove(key);
                    catalog.weaponMounts.Remove(adapter);
                    if (catalog.IndexLookup.Count > 0 && ReferenceEquals(catalog.IndexLookup.Last(), adapter))
                        catalog.IndexLookup.RemoveAt(catalog.IndexLookup.Count - 1);
                    UnityEngine.Object.Destroy(adapter);
                }
                UnityEngine.Object.Destroy(container);
                throw;
            }
        }

        private static int[] FittingStations(HardpointSet[] sets, Profile profile, WeaponMount mount) =>
            profile.stations.Distinct().OrderBy(station => station).Where(station =>
            {
                int index = PayloadRegistry.WingSetIndex(station);
                bool outer = (station - PayloadRegistry.FirstWingStation) % 4 == 3;
                if (index < 0) return false;
                return index < sets.Length && sets[index]?.hardpoints?.Count == 1 &&
                    sets[index].hardpoints[0].HardpointIndex == station &&
                    sets[index].hardpoints[0].transform != null &&
                    sets[index].hardpoints[0].transform.name.StartsWith("HP_Wing_", StringComparison.Ordinal) &&
                    (!outer || profile.allowOuterStation && mount.info != null && !mount.info.bomb &&
                     mount.info.missile && mount.info.effectiveness.antiAir > 0) &&
                    PayloadRegistry.Fits(mount, false, outer);
            }).Select(PayloadRegistry.WingSetIndex).ToArray();

        private static bool SupportedSource(WeaponMount source, bool providerPackage = false) =>
            source.prefab != null && source.info?.weaponPrefab != null &&
            (providerPackage || source.info.bomb || source.info.missile) && !string.IsNullOrEmpty(source.jsonKey) &&
            (providerPackage || source.jsonKey.IndexOf("internal", StringComparison.OrdinalIgnoreCase) < 0) &&
            source.IsAllowed(providerPackage) && !source.Troops && !source.Cargo && !source.GunAmmo && !source.turret &&
            !source.radar && !source.countermeasure && !source.missileBay &&
            !source.tailHook && !source.slingloadHook && source.prefab.GetComponentsInChildren<UnitPart>(true).Length == 0 &&
            source.prefab.GetComponentsInChildren<Weapon>(true).All(weapon => weapon is MountedMissile) &&
            (providerPackage || source.prefab.GetComponentsInChildren<BayDoor>(true).Length == 0);

        private static bool IsEnabledBelowRoot(MountedMissile mounted, Transform root)
        {
            if (!mounted.enabled) return false;
            for (var current = mounted.transform; current != root; current = current.parent)
            {
                if (!current.gameObject.activeSelf) return false;
            }
            return true;
        }

        private static Material FixtureMaterial() => AircraftRegistry.Model.Nodes.Select(node => node.Material).FirstOrDefault(m =>
            m != null && m.name == "Structural_Dark_Steel");

        private sealed class MeasuredShoe
        {
            internal Vector3 Center;
            internal Vector3[] Foot;
        }

        private static bool TryAddMeasuredFixture(Transform container, string source, out string evidence)
        {
            evidence = "fixture=standard";
            bool airToAir = source == FourAamSourceKey;
            if (!airToAir && source != FourAgmSourceKey) return false;

            var rackSteel = FixtureMaterial();
            var stores = container.GetComponentsInChildren<MountedMissile>(true)
                .Where(store => IsEnabledBelowRoot(store, container)).ToArray();
            if (rackSteel == null || stores.Length != 4)
            {
                evidence = "fixture=standard;contact_fallback=unexpected_store_count_or_material";
                return false;
            }

            // Both installed meshes are GPU-only. These four local contacts
            // were sampled from triangles on the native rail crown or store
            // back. Check the source identity before using the measurements.
            var datum = airToAir
                ? new[] { new Vector3(-.014f,.0891372f,-.18f), new Vector3(.014f,.0891372f,-.18f),
                          new Vector3(.014f,.0891372f,.22f), new Vector3(-.014f,.0891372f,.22f) }
                : new[] { new Vector3(-.115f,.2714250f,-.24f), new Vector3(.115f,.2714250f,-.24f),
                          new Vector3(.115f,.2718014f,.33f), new Vector3(-.115f,.2718014f,.33f) };
            string meshName = airToAir ? "launchpylon1" : "Aryx_FastAShM1";
            int vertexCount = airToAir ? 848 : 1488;
            Vector3 boundsCenter = airToAir ? new Vector3(0f,.0150543f,-.0506805f) : new Vector3(0f,.0008488f,.3324441f);
            Vector3 boundsSize = airToAir ? new Vector3(.1482651f,.1990445f,2.0797319f) : new Vector3(.8041068f,.5444642f,6.0260878f);
            var shoes = new List<MeasuredShoe>(stores.Length);
            var distinctSurfaces = new HashSet<Transform>();
            foreach (var store in stores)
            {
                var seat = airToAir ? store.transform.parent : store.transform;
                var mesh = seat?.GetComponent<MeshFilter>()?.sharedMesh;
                if (mesh == null || mesh.name != meshName || mesh.vertexCount != vertexCount ||
                    (mesh.bounds.center-boundsCenter).sqrMagnitude > .000004f || (mesh.bounds.size-boundsSize).sqrMagnitude > .000004f ||
                    !distinctSurfaces.Add(seat))
                {
                    evidence = "fixture=standard;contact_fallback=provider_seating_mesh_changed";
                    return false;
                }

                var foot = datum.Select(point => container.InverseTransformPoint(seat.TransformPoint(point))).ToArray();
                if (foot.Any(point => !float.IsFinite(point.sqrMagnitude) || point.y > FixtureBottomM + .006f))
                {
                    evidence = "fixture=standard;contact_fallback=provider_seating_position_changed";
                    return false;
                }
                shoes.Add(new MeasuredShoe { Foot = foot, Center = (foot[0] + foot[1] + foot[2] + foot[3]) * .25f });
            }

            AddHousing(container, "Saddle", Vector3.zero, .61f, .49f, FixtureTopM, -.13f, .06f, rackSteel);
            float front = Mathf.Min(-.16f, shoes.Min(shoe => shoe.Foot.Min(point => point.z)) - .13f);
            float rear = Mathf.Max(.16f, shoes.Max(shoe => shoe.Foot.Max(point => point.z)) + .13f);
            AddHousing(container, "LongitudinalSpine", new Vector3(0f,0f,(front+rear)*.5f), .29f, rear-front, -.105f, -.165f, .032f, rackSteel);

            int beamIndex = 0;
            foreach (var row in shoes.GroupBy(shoe => Mathf.RoundToInt(shoe.Center.z * 5f)).OrderBy(row => row.Key))
            {
                var feet = row.SelectMany(shoe => shoe.Foot).ToArray();
                float left = Mathf.Min(-.15f, feet.Min(point => point.x) - .069f);
                float right = Mathf.Max(.15f, feet.Max(point => point.x) + .069f);
                float near = feet.Min(point => point.z) - .075f;
                float far = feet.Max(point => point.z) + .075f;
                Vector3 center = new Vector3((left+right)*.5f,0f,(near+far)*.5f);
                AddHousing(container, $"SupportBeam_{++beamIndex:D2}", center, right-left, far-near, -.084f, -.191f, .036f, rackSteel);
            }

            for (int i = 0; i < shoes.Count; i++)
            {
                var shoe = shoes[i];
                Vector3 center = new Vector3(shoe.Center.x,0f,shoe.Center.z);
                var corners = new Vector3[8];
                for (int j = 0; j < 4; j++)
                {
                    var point = shoe.Foot[j] - center;
                    corners[j] = point - Vector3.up * ShoeOverlapM;
                    corners[j+4] = new Vector3(point.x + Mathf.Sign(point.x) * .033f,
                        -.135f, point.z + Mathf.Sign(point.z) * .042f);
                }
                AddHousingMesh(container, $"MeasuredRailSeat_{i+1:D2}", center, corners, rackSteel);
            }

            evidence = $"fixture=measured_store_seats;contact_mesh={meshName};measured_shoes={shoes.Count};support_beams={beamIndex};" +
                $"contact_overlap_m={ShoeOverlapM:F3};store_and_launch_transforms_retained=True";
            return true;
        }

        private static void AddFixture(Transform parent, int copies, float spacing, float width, float storeTop)
        {
            var material = FixtureMaterial();
            if (material == null) return;
            float span = Mathf.Max(.76f, (copies - 1) * spacing + Mathf.Min(.56f, width));
            AddHousing(parent, "Saddle", Vector3.zero, .61f, .49f, FixtureTopM, -.13f, .06f, material);
            AddHousing(parent, "Crossbeam", Vector3.zero, span, .54f, -.09f, FixtureBottomM, .04f, material);
            for (int lane = 0; lane < copies; lane++)
            {
                float x = (lane - (copies - 1) * .5f) * spacing;
                AddHousing(parent, $"RailSeat_{lane + 1:D2}", new Vector3(x, 0f, 0f),
                    .22f, .42f, -.13f, storeTop, .03f, material);
            }
        }

        private static void AddHousing(Transform parent, string name, Vector3 center, float width, float length,
            float top, float bottom, float taper, Material material)
        {
            float x = width * .5f, z = length * .5f;
            var corners = new[] {
                new Vector3(-x + taper, bottom, -z + taper), new Vector3(x - taper, bottom, -z + taper),
                new Vector3(x - taper, bottom, z - taper), new Vector3(-x + taper, bottom, z - taper),
                new Vector3(-x, top, -z), new Vector3(x, top, -z), new Vector3(x, top, z), new Vector3(-x, top, z)
            };
            AddHousingMesh(parent, name, center, corners, material);
        }

        private static void AddHousingMesh(Transform parent, string name, Vector3 center, Vector3[] corners, Material material)
        {
            int[] quads = { 0, 1, 2, 3, 7, 6, 5, 4, 1, 0, 4, 5, 2, 1, 5, 6, 3, 2, 6, 7, 0, 3, 7, 4 };
            var vertices = quads.Select(i => corners[i]).ToArray();
            var triangles = new int[36];
            for (int i = 0; i < 6; i++)
            {
                int v = i * 4, t = i * 6;
                triangles[t] = v; triangles[t + 1] = v + 1; triangles[t + 2] = v + 2;
                triangles[t + 3] = v; triangles[t + 4] = v + 2; triangles[t + 5] = v + 3;
            }
            var mesh = new Mesh { name = "DFB_" + name, vertices = vertices, triangles = triangles };
            mesh.RecalculateNormals();
            mesh.RecalculateBounds();
            var node = new GameObject("DFB_" + name);
            node.transform.SetParent(parent, false);
            node.transform.localPosition = center;
            node.AddComponent<MeshFilter>().sharedMesh = mesh;
            node.AddComponent<MeshRenderer>().sharedMaterial = material;
        }
    }

    public sealed class FortressCompositeRackVisual : MonoBehaviour
    {
        [SerializeField] private Renderer[] hardware = Array.Empty<Renderer>();
        private bool shown = true;

        internal void Configure()
        {
            hardware = GetComponentsInChildren<Renderer>(true).Where(renderer => renderer.enabled &&
                renderer.GetComponentInParent<MountedMissile>(true) == null).ToArray();
        }

        internal bool Hidden => hardware != null && hardware.Length > 0 && hardware.All(renderer => renderer == null || !renderer.enabled);

        internal void SetInstalled(bool installed)
        {
            if (shown == installed) return;
            shown = installed;
            foreach (var renderer in hardware)
                if (renderer != null) renderer.enabled = installed;
        }
    }
}
