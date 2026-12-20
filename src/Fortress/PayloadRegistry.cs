using System;
using System.Collections.Generic;
using System.Linq;
using BepInEx.Configuration;
using HarmonyLib;
using Mirage;
using NuclearOption.SavedMission;
using UnityEngine;

namespace DFB.Fortress
{
    internal static class PayloadRegistry
    {
        internal const string NuclearBayPreset = "Fortress nuclear bay";
        internal const string CentralBayName = "Central bay";
        internal const int BayMountCount = 8, WingMountCount = 8;
        // Keep the eight shipped rack IDs stable for saved loadouts and rack profiles.
        internal const int FirstWingStation = 7;
        internal const int EighthBayStation = FirstWingStation + WingMountCount;
        internal const int PhysicalStoreCount = BayMountCount + WingMountCount;
        internal const int PayloadSetCount = 1 + WingMountCount;
        internal const int CannonSetIndex = PayloadSetCount;
        internal const int JammingSetIndex = PayloadSetCount + 1;
        internal const int LoadoutSetCount = JammingSetIndex + 1;
        internal const string NuclearBombKey = "DFB_FilmNuclear1000_Internal";
        private const string ConventionalBombKey = "DFB_FilmHeavy_Internal";
        internal const string NuclearBombDisplayName = "Nuclear Bomb";
        internal const string ConventionalBombDisplayName = "Cluster Bomb";
        internal const float NuclearBombYieldKilotons = 1000f;
        private const float FilmBombMassKg = 1000f;
        internal const float NuclearBombMassKg = FilmBombMassKg;
        private const float GameYieldUnitsPerKiloton = 1_000_000f;
        private const float DefaultBombPriceMillions = .001f;
        private static ConfigEntry<float> bombPrice;
        internal static float FilmBombPriceMillions => Mathf.Min(bombPrice?.Value ?? DefaultBombPriceMillions,
            FortressPresentation.AirframePriceMillions / (BayMountCount + 1));

        internal static void BindSettings(ConfigFile config)
        {
            bombPrice = config.Bind("Fortress Balance", "BombPriceMillions", DefaultBombPriceMillions,
                new ConfigDescription("Price of each Fortress-made bay bomb in millions. A full bay costs less than the airframe.",
                    new AcceptableValueRange<float>(0f, 1f)));
        }

        private static WeaponMount Find(string key) => Encyclopedia.WeaponLookup.TryGetValue(key, out var value) ? value : null;
        private static WeaponMount Pick(params string[] keys) => keys.Select(Find).FirstOrDefault(m => m != null);
        private static List<WeaponMount> Options(params string[] keys) => new[] { (WeaponMount)null }.Concat(keys.Select(Find).Where(m => m != null)).Distinct().ToList();
        internal static bool IsBayStation(int station) =>
            (uint)station < FirstWingStation || station == EighthBayStation;
        internal static int BayStation(int index) => index == BayMountCount - 1 ? EighthBayStation : index;
        internal static int WingSetIndex(int physicalStation) =>
            physicalStation >= FirstWingStation && physicalStation < EighthBayStation ? 1 + physicalStation - FirstWingStation : -1;
        internal static Bounds? Measure(WeaponMount mount)
        {
            if (mount?.prefab == null) return null;
            var root = mount.prefab.transform; var bounds = new Bounds(); bool first = true;
            foreach (var filter in root.GetComponentsInChildren<MeshFilter>(true))
            {
                var renderer = filter.GetComponent<Renderer>();
                if (filter.sharedMesh == null || renderer == null || !renderer.enabled) continue;
                bool visible = true;
                for (var part = filter.transform; part != root; part = part.parent)
                    if (!part.gameObject.activeSelf) { visible = false; break; }
                if (!visible) continue;
                var b = filter.sharedMesh.bounds;
                for (int mask = 0; mask < 8; mask++)
                {
                    var corner = b.center + Vector3.Scale(b.extents, new Vector3((mask & 1) == 0 ? -1 : 1, (mask & 2) == 0 ? -1 : 1, (mask & 4) == 0 ? -1 : 1));
                    var point = root.InverseTransformPoint(filter.transform.TransformPoint(corner));
                    if (first) { bounds = new Bounds(point, Vector3.zero); first = false; } else bounds.Encapsulate(point);
                }
            }
            return first ? (Bounds?)null : bounds;
        }
        internal static bool Fits(WeaponMount mount, bool bay, bool outer)
        {
            if (mount == null) return true;
            var bounds = Measure(mount); if (!bounds.HasValue) return false;
            var size = bounds.Value.size;
            return bay ? size.x <= 2.32f && size.y <= 2.32f && size.z <= 3.75f :
                outer ? size.x <= 3.8f && size.y <= 3f && size.z <= 8f :
                size.x <= 4.5f && size.y <= 4.5f && size.z <= 14f;
        }
        private static void HideOriginal(GameObject root)
        { foreach (var renderer in root.GetComponentsInChildren<Renderer>(true)) renderer.enabled = false; }

        internal static bool IsOneTonNuclearMount(WeaponMount mount) => IsOneTonFilmMount(mount, true);
        internal static bool IsOneTonConventionalMount(WeaponMount mount) => IsOneTonFilmMount(mount, false);

        private static bool IsOneTonFilmMount(WeaponMount mount, bool nuclear) => mount != null &&
            mount.jsonKey == (nuclear ? NuclearBombKey : ConventionalBombKey) &&
            mount.mountName == (nuclear ? NuclearBombDisplayName : ConventionalBombDisplayName) &&
            mount.info != null && mount.info.nuclear == nuclear && mount.ammo == 1 &&
            Mathf.Abs(mount.emptyMass) < .01f && Mathf.Abs(mount.mass - FilmBombMassKg) < .01f &&
            Mathf.Abs(mount.info.massPerRound - FilmBombMassKg) < .01f;

        private static WeaponMount FilmBomb(Encyclopedia enc, Transform templates, bool nuclear)
        {
            var source = nuclear ? Find("nuclearBomb1_strategic_internal") :
                Pick("bomb_cluster1_single_internal", "bomb_cluster1_single");
            if (source == null || source.info?.weaponPrefab == null || source.prefab == null ||
                (nuclear && (!source.info.nuclear || !source.info.strategic)))
                throw new InvalidOperationException(nuclear
                    ? "Stock strategic GPO-N bomb behavior is unavailable."
                    : "Stock heavy-bomb behavior is unavailable.");
            string key = nuclear ? NuclearBombKey : ConventionalBombKey;
            var model = AircraftRegistry.Model;
            int index = model.Nodes.FindIndex(n => n.Kind == 11 && Mathf.RoundToInt(n.Parameter) == 0);
            if (index < 0) throw new InvalidOperationException("Film heavy-bomb model is absent.");
            var info = UnityEngine.Object.Instantiate(source.info);
            info.name = key + "_Info";
            info.weaponName = nuclear ? NuclearBombDisplayName : ConventionalBombDisplayName;
            info.weaponIcon = FortressPresentation.BayBombIcon(source.info.weaponIcon);
            info.shortName = nuclear ? NuclearBombDisplayName : ConventionalBombDisplayName;
            info.description = nuclear
                ? "Film-inspired strategic bay store. Game blast yield 1 Mt (1,000 kt). Individual mounted mass 1 t (1,000 kg). The loadout total includes every store and ammunition."
                : "Film-inspired conventional armored bay store. Individual mounted mass 1 t (1,000 kg).";
            var projectile = UnityEngine.Object.Instantiate(source.info.weaponPrefab, templates, false); projectile.name = key + "_Projectile";
            var missile = projectile.GetComponent<Missile>();
            if (missile == null) throw new InvalidOperationException("Bomb projectile lacks the stock Missile component.");
            var def = UnityEngine.Object.Instantiate((MissileDefinition)((Unit)missile).definition);
            def.name = key + "_Definition"; def.jsonKey = def.name; def.unitName = info.weaponName; def.unitPrefab = projectile;
            def.value = FilmBombPriceMillions;
            ((Unit)missile).definition = def;
            var identity = projectile.GetComponent<NetworkIdentity>();
            int hash = nuclear ? 1330009156 : 1330009155;
            if (identity == null || Resources.FindObjectsOfTypeAll<NetworkIdentity>().Any(n => n != identity && n.PrefabHash == hash))
                throw new InvalidOperationException("Film bomb needs its own network prefab hash: " + key);
            identity.PrefabHash = hash;
            float donorMass = missile.GetMass();
            // Native mounts and release use different definition and projectile fields.
            var projectileMass = AccessTools.Field(typeof(Missile), "mass");
            var cachedMass = AccessTools.DeclaredField(typeof(MissileDefinition), "cachedMass");
            if (projectileMass?.FieldType != typeof(float) || cachedMass?.FieldType != typeof(float?))
                throw new InvalidOperationException("The Fortress bomb's native mass fields are unavailable.");
            ((UnitDefinition)def).mass = FilmBombMassKg;
            projectileMass.SetValue(missile, FilmBombMassKg);
            cachedMass.SetValue(def, null);
            var bombBody = projectile.GetComponent<Rigidbody>();
            if (bombBody != null) bombBody.mass = FilmBombMassKg;
            info.weaponPrefab = projectile;
            FortressBombDynamics.Configure(missile, def, info);
            if (!nuclear) FortressClusterStore.Configure(missile, info);
            float donorYieldKilotons = 0f;
            if (nuclear)
            {
                // The installed game's Warhead passes blastYield * 1E-06 to Shockwave.yieldKilotons.
                var blastYield = AccessTools.Field(typeof(Missile), "blastYield");
                var warhead = AccessTools.Field(typeof(Missile), "warhead");
                if (blastYield?.FieldType != typeof(float) || warhead?.GetValue(missile) == null)
                    throw new InvalidOperationException("The stock strategic bomb lacks its game yield or warhead state.");
                donorYieldKilotons = (float)blastYield.GetValue(missile) / GameYieldUnitsPerKiloton;
                if (!float.IsFinite(donorYieldKilotons) || donorYieldKilotons <= 0f)
                    throw new InvalidOperationException("The stock strategic bomb's game yield is invalid.");
                blastYield.SetValue(missile, NuclearBombYieldKilotons * GameYieldUnitsPerKiloton);
            }
            HideOriginal(projectile); model.BuildStore(index, projectile.transform);
            ((INetworkDefinition)def).LookupIndex = enc.IndexLookup.Count;
            enc.missiles.Add(def); enc.IndexLookup.Add(def); Encyclopedia.Lookup.Add(def.jsonKey, def);
            var mount = UnityEngine.Object.Instantiate(source); mount.name = key; mount.jsonKey = key; mount.info = info;
            // The stock single CBO-400 templates are intentionally disabled. The new custom store
            // must not inherit that hidden template flag or disappear from the native selector.
            NativeBattery.Set(mount, "disabled", false);
            NativeBattery.Set(mount, "isEventContent", false);
            mount.dontAutomaticallyAddToEncyclopedia = false;
            mount.prefab = UnityEngine.Object.Instantiate(source.prefab, templates, false); mount.prefab.name = key + "_Mount";
            HideOriginal(mount.prefab);
            var mounted = mount.prefab.GetComponentsInChildren<MountedMissile>(true);
            if (mounted.Length != 1) throw new InvalidOperationException("Heavy-bomb template must contain exactly one mounted store.");
            mounted[0].info = info;
            FortressBombDynamics.ConfigureMountedRelease(mounted[0]);
            if (mounted[0].transform != mount.prefab.transform) mounted[0].transform.SetParent(mount.prefab.transform, false);
            mount.prefab.transform.localPosition = Vector3.zero; mount.prefab.transform.localRotation = Quaternion.identity;
            mounted[0].transform.localPosition = Vector3.zero;
            mounted[0].transform.localRotation = Quaternion.identity;
            model.BuildStore(index, mounted[0].transform);
            mount.ammo = 1; mount.mountName = info.weaponName; mount.GearSafety = true; mount.GroundSafety = true;
            mount.emptyMass = 0f;
            mount.emptyCost = 0f;
            mount.RCS = mount.emptyRCS = 0f;
            mount.Initialize();
            if (!mount.IsAllowed(false)) throw new InvalidOperationException("Custom bay store is disabled: " + key);
            if (info.costPerRound != def.value || mount.emptyCost != 0f ||
                BayMountCount * (mount.emptyCost + info.costPerRound) >= FortressPresentation.AirframePriceMillions)
                throw new InvalidOperationException("Fortress bay pricing differs between the mounted bomb and its native projectile.");
            if (!IsOneTonFilmMount(mount, nuclear) || Mathf.Abs(missile.GetMass() - FilmBombMassKg) > .01f ||
                Mathf.Abs(def.GetMass() - FilmBombMassKg) > .01f || Mathf.Abs(((UnitDefinition)def).mass - FilmBombMassKg) > .01f ||
                (bombBody != null && Mathf.Abs(bombBody.mass - FilmBombMassKg) > .01f))
                throw new InvalidOperationException("Fortress bay store mass differs between mounting and release.");
            ((INetworkDefinition)mount).LookupIndex = enc.IndexLookup.Count;
            enc.weaponMounts.Add(mount); enc.IndexLookup.Add(mount); Encyclopedia.WeaponLookup.Add(key, mount);
            if (nuclear)
                Plugin.Log.LogInfo($"Fortress bay nuclear store: donor={source.jsonKey};donor_game_yield_kt={donorYieldKilotons:F1};" +
                    $"game_yield_kt={NuclearBombYieldKilotons:F0};round_mass_kg={info.massPerRound:F1};" +
                    $"mounted_mass_kg={mount.mass:F1};full_bay_mass_kg={mount.mass*BayMountCount:F1};native_strategic={info.strategic};" +
                    $"price_per_round_m={info.costPerRound:F6};full_bay_price_m={BayMountCount * info.costPerRound:F6}.");
            else
                Plugin.Log.LogInfo($"Fortress bay conventional store: donor={source.jsonKey};donor_round_kg={donorMass:F0};" +
                    $"mounted_mass_kg={mount.mass:F0};full_bay_mass_kg={mount.mass*BayMountCount:F0};native_nuclear={info.nuclear};" +
                    $"price_per_round_m={info.costPerRound:F6};full_bay_price_m={BayMountCount * info.costPerRound:F6}.");
            return mount;
        }

        internal static void Configure(Encyclopedia enc, Aircraft aircraft, AircraftDefinition definition, Transform[] nodes, Transform templates)
        {
            var model = AircraftRegistry.Model;
            // Older geometry-only exports remain loadable during development.
            if (!model.Nodes.Any(n => n.Kind == 12)) return;
            var heavyInternal = FilmBomb(enc, templates, nuclear: false);
            var nuclearInternal = FilmBomb(enc, templates, nuclear: true);
            if (!Fits(nuclearInternal, bay: true, outer: false))
                throw new InvalidOperationException("The Fortress nuclear bomb visual does not fit its central bay.");
            var nativeDoors = aircraft.GetComponentsInChildren<BayDoor>(true);
            bool openBay = !model.Nodes.Any(n => n.Kind == 2);
            var body = aircraft.GetComponentsInChildren<UnitPart>(true).First(p => p.parentUnit == aircraft && p.rb != null);
            var sets = new HardpointSet[PayloadSetCount];
            var bayOptions = Options("bomb_500_internal", "bomb_500_internalx2", "bomb_500_internalx4_flat", "bomb_250_internalx3", "bomb_250_internalx8", "bomb_penetrator1_internalx2");
            bayOptions.Insert(1, heavyInternal);
            bayOptions.Insert(2, nuclearInternal);
            sets[0] = new HardpointSet { name = CentralBayName, precludingHardpointSets = new List<byte>(),
                weaponOptions = bayOptions.Where(mount => Fits(mount, bay: true, outer: false)).ToList() };
            if (!sets[0].weaponOptions.Contains(heavyInternal) || !sets[0].weaponOptions.Contains(nuclearInternal))
                throw new InvalidOperationException("Central Bay must offer both custom bomb types.");
            var configuredStations = new HashSet<int>();
            for (int i = 0; i < model.Nodes.Count; i++)
            {
                var node = model.Nodes[i]; if (node.Kind != 12) continue;
                int station = Mathf.RoundToInt(node.Parameter);
                if (station < 0 || station >= PhysicalStoreCount || !configuredStations.Add(station))
                    throw new InvalidOperationException("Invalid or duplicate physical payload station " + station);
                bool bay = IsBayStation(station);
                var hardpoint = new Hardpoint { transform = nodes[i], part = body, bayDoors = bay && !openBay ? nativeDoors : Array.Empty<BayDoor>(),
                    doorOpenDuration = openBay ? 0f : 1.5f, HardpointIndex = station, BuiltInWeapons = Array.Empty<Weapon>(), BuiltInTurrets = Array.Empty<Turret>() };
                var pylonField = AccessTools.Field(typeof(Hardpoint), "pylonOptions");
                pylonField.SetValue(hardpoint, Array.CreateInstance(pylonField.FieldType.GetElementType(), 0));
                if (bay)
                {
                    sets[0].hardpoints.Add(hardpoint);
                    continue;
                }
                bool outer = (station - FirstWingStation) % 4 == 3;
                var options = outer ? Options("AAM1_triple", "AAM2_double", "AAM2_triple", "AAM3_double", "AAM4_double") :
                    Options("AGM_heavyx2", "AGM1_quad", "ARM1_double", "AShM1_single", "AShM2_double", "AShM3_single", "AAM2_triple", "AAM4_double");
                options = options.Where(mount => Fits(mount, bay: false, outer: outer)).ToList();
                if (options.Count < 2) throw new InvalidOperationException("No fitting store for station " + station);
                int group = WingSetIndex(station);
                sets[group] = new HardpointSet { name = FortressLoadoutMenu.WingCaption(group),
                    precludingHardpointSets = new List<byte>(), weaponOptions = options, hardpoints = new List<Hardpoint> { hardpoint } };
            }
            if (configuredStations.Count != PhysicalStoreCount || sets.Any(s => s == null))
                throw new InvalidOperationException("Incomplete bay/wing hardpoint layout.");
            sets[0].hardpoints.Sort((a, b) => a.HardpointIndex.CompareTo(b.HardpointIndex));
            aircraft.weaponManager.hardpointSets = sets;
            Loadout Make(int mode)
            {
                var loadout = new Loadout();
                for (int i = 0; i < PayloadSetCount; i++)
                {
                    WeaponMount choice;
                    if (i == 0) choice = mode == 2 ? Pick("bomb_250_internalx8", "bomb_500_internalx4_flat") : heavyInternal;
                    else
                    {
                        int wing = (i - 1) % 4;
                        if (wing == 3 || mode == 3) choice = mode == 3 ? Pick("AAM2_triple", "AAM4_double") : Pick("AAM4_double", "AAM2_triple");
                        else if (mode == 0) choice = wing == 0 ? Pick("AGM_heavyx2", "AGM1_quad") : wing == 1 ? Pick("AShM1_single", "AShM3_single") : Pick("AAM2_triple", "AAM4_double");
                        else if (mode == 1) choice = wing == 0 ? Pick("AShM3_single", "AShM1_single") : wing == 1 ? Pick("AGM_heavyx2", "AGM1_quad") : Pick("AAM2_triple", "AAM4_double");
                        else choice = wing == 0 ? Pick("AShM3_single", "AShM1_single") : wing == 1 ? Pick("AGM_heavyx2", "AShM1_single") : Pick("ARM1_double", "AGM_heavyx2");
                    }
                    if (!sets[i].weaponOptions.Contains(choice)) choice = sets[i].weaponOptions.First(m => m != null);
                    loadout.mounts.Add(Loadout.Mount.FromWeaponMountSafe(choice));
                }
                return loadout;
            }
            var empty = FortressLoadouts.Empty(PayloadSetCount);
            var bombing = Make(0); var mixed = Make(1); var standoff = Make(2); var air = Make(3);
            var nuclearBay = FortressLoadouts.Empty(PayloadSetCount);
            nuclearBay.SetWeapon(0, nuclearInternal);
            definition.aircraftParameters.DefaultPlayerLoadout = nuclearBay;
            definition.aircraftParameters.StandardLoadouts = new[] {
                new StandardLoadout { Name = "Fortress flight check", FuelRatio = .70f, loadout = empty },
                new StandardLoadout { Name = "Mixed heavy strike", FuelRatio = 1f, loadout = mixed },
                new StandardLoadout { Name = "Fortress armored bombing", FuelRatio = 1f, loadout = bombing },
                new StandardLoadout { Name = "Heavy standoff / maritime", FuelRatio = 1f, loadout = standoff },
                new StandardLoadout { Name = "Air defence fortress", FuelRatio = 1f, loadout = air },
                new StandardLoadout { Name = NuclearBayPreset, FuelRatio = .35f, loadout = nuclearBay } };
            Plugin.Log.LogInfo($"Configured one central bay with {BayMountCount} physical mounts and {WingMountCount} separate wing stations.");
        }
    }
}
