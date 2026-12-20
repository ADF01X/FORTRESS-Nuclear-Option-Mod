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
    internal static class NativeBattery
    {
        internal const string RearPrefix = "DFB_Fortress_Rear_";
        internal const string RearInfoKey = RearPrefix + "Battery_Info";
        internal const string UpperInfoKey = "DFB_Fortress_Battery_Info";
        internal const string LowerInfoKey = "DFB_Fortress_Ventral_Battery_Info";
        internal const string NoseInfoKey = "DFB_Fortress_Nose_Battery_Info";
        private const string BatteryKey = "DFB_Fortress_Battery_Ammo";
        internal const float DefaultSpeedMultiplier = 11.25f, DefaultEngagementM = 25000f, DefaultProjectileRangeM = 25000f;
        internal const float DefaultFireRateMultiplier = 2.5f;
        internal const float PointDefenceAimRefreshSeconds = .12f, MainAimRefreshSeconds = .15f;
        private const float DefaultSpreadMps = 1.5f;
        private const float GroundRateScale = .8f, GroundShellScale = 1.30f;
        private const float PointDefenceRateScale = 1.05f, AntiAirBlastScale = 1.08f;
        internal const int RoundsPerTurret = 30000;
        private const float DefaultRoundMassKg = .010f, DefaultRoundCostScale = 0f;
        private static readonly Dictionary<WeaponInfo, WeaponMount> BatteryFeeds = new Dictionary<WeaponInfo, WeaponMount>();
        private static ConfigEntry<float> speedMultiplier, projectileRange, spreadMps;
        internal static float ProjectileTravelMeters => projectileRange?.Value ?? DefaultProjectileRangeM;
        internal static float AutomaticRangeMeters => ProjectileTravelMeters;
        private static ConfigEntry<float> fireRateMultiplier, tracerBrightnessMultiplier, muzzleFlashSizeMultiplier;
        private static ConfigEntry<float> roundMassKg, roundCostScale;
        internal const int RearYawKind = 21, RearPitchKind = 22, RearMuzzleKind = 23;
        internal const float RearMinimumPitch = -5f;

        internal static void BindSettings(ConfigFile config)
        {
            const string section = "Fortress Cannons";
            speedMultiplier = config.Bind(section, "ProjectileSpeedMultiplier", DefaultSpeedMultiplier,
                new ConfigDescription("Initial projectile speed relative to the stock game cannon. Applied on launch.",
                    new AcceptableValueRange<float>(1f, 12f)));
            // Upgrade the profiles previously written by the mod as defaults.
            if (Mathf.Approximately(speedMultiplier.Value, 5f) || Mathf.Approximately(speedMultiplier.Value, 9f))
                speedMultiplier.Value = DefaultSpeedMultiplier;
            projectileRange = config.Bind(section, "ProjectileRangeM", DefaultProjectileRangeM,
                new ConfigDescription("Shared automatic/manual lock and HUD range, and nominal level-flight cannon reach after native drag, in metres. Applied on launch.",
                    new AcceptableValueRange<float>(10000f, 40000f)));
            spreadMps = config.Bind(section, "CannonSpreadMps", DefaultSpreadMps,
                new ConfigDescription("Maximum native random velocity spread in metres per second. The angular cone remains tighter than the stock gun.",
                    new AcceptableValueRange<float>(.1f, 20f)));
            fireRateMultiplier = config.Bind(section, "FireRateMultiplier", DefaultFireRateMultiplier,
                new ConfigDescription("Common rate-of-fire multiplier for all four cannon groups. Each ammunition role retains its own rate. Applied on launch.",
                    new AcceptableValueRange<float>(1f, 3f)));
            if (Mathf.Approximately(fireRateMultiplier.Value, 2f)) fireRateMultiplier.Value = DefaultFireRateMultiplier;
            tracerBrightnessMultiplier = config.Bind(section, "TracerBrightnessMultiplier", 9f,
                new ConfigDescription("HDR brightness of the role-colored tracers relative to stock luminance. Applied on launch.",
                    new AcceptableValueRange<float>(9f, 18f)));
            muzzleFlashSizeMultiplier = config.Bind(section, "MuzzleFlashSizeMultiplier", 1.65f,
                new ConfigDescription("Muzzle-flash size relative to the previous Fortress effect. Applied on launch.",
                    new AcceptableValueRange<float>(1f, 2.5f)));
            roundMassKg = config.Bind(section, "CannonRoundMassKg", DefaultRoundMassKg,
                new ConfigDescription("Fortress cannon ammunition weight per round. Applied on launch.",
                    new AcceptableValueRange<float>(.001f, .05f)));
            if (Mathf.Approximately(roundMassKg.Value, .015f)) roundMassKg.Value = DefaultRoundMassKg;
            roundCostScale = config.Bind(section, "CannonRoundCostMultiplier", DefaultRoundCostScale,
                new ConfigDescription("Fortress cannon ammunition price relative to the stock cannon round. Applied on launch.",
                    new AcceptableValueRange<float>(0f, .1f)));
        }

        internal static void Set(object instance, string name, object value)
        {
            var field = AccessTools.Field(instance.GetType(), name);
            if (field == null) throw new MissingFieldException(instance.GetType().Name, name);
            if (field.FieldType.IsEnum) value = Enum.ToObject(field.FieldType, value);
            field.SetValue(instance, value);
        }

        internal static void Configure(Encyclopedia enc, Aircraft aircraft, AircraftDefinition definition,
            Transform[] nodes, Transform templates)
        {
            // Stock runtime resources only. No reference-MOD resource is copied.
            var donorDefinition = enc.aircraft.FirstOrDefault(a => a.jsonKey == "CAS1" && a.unitPrefab != null &&
                a.unitPrefab.GetComponentInChildren<Gun>(true) != null);
            if (donorDefinition == null) throw new InvalidOperationException("Stock Brawler gun is unavailable.");
            var donor = donorDefinition.unitPrefab.GetComponentInChildren<Gun>(true);
            float speedScale = speedMultiplier?.Value ?? DefaultSpeedMultiplier;
            float travel = ProjectileTravelMeters;
            float engagement = AutomaticRangeMeters;
            float nativeSpread = (float)AccessTools.Field(typeof(Gun), "bulletSpread").GetValue(donor);
            float spread = Mathf.Min(spreadMps?.Value ?? DefaultSpreadMps, nativeSpread * speedScale * .60f);
            float fireRateScale = fireRateMultiplier?.Value ?? DefaultFireRateMultiplier;
            float tracerBrightness = tracerBrightnessMultiplier?.Value ?? 9f;
            float mainFireRate = 900f * fireRateScale;
            float rearBaseRate = (float)AccessTools.Field(typeof(Gun), "fireRate").GetValue(donor) * fireRateScale;
            float groundFireRate = mainFireRate * GroundRateScale;
            float noseFireRate = mainFireRate * PointDefenceRateScale;
            float rearFireRate = rearBaseRate * PointDefenceRateScale;
            Color stockTracer = (Color)AccessTools.Field(typeof(Gun), "tracerColor").GetValue(donor);
            Color antiAirTracer = RoleTracer(stockTracer, new Color(1f, .68f, .09f), tracerBrightness);
            Color groundTracer = RoleTracer(stockTracer, new Color(1f, .25f, .05f), tracerBrightness);
            // Original SPAAG1/Turret/gun HDR RGB: (6.869933, 63.999992, 0), resources.assets path 68871.
            Color pointDefenceTracer = RoleTracer(stockTracer, new Color(.10734272f, 1f, 0f), tracerBrightness * 1.20f);
            var highExplosive = enc.weaponMounts.FirstOrDefault(mount => mount != null && mount.jsonKey == "turret_30mmHE_750")?.info ?? donor.info;
            var navalHeavy = enc.weaponMounts.FirstOrDefault(mount => mount != null && mount.jsonKey == "76mmSideMount")?.info ?? donor.info;

            // Native threat scoring intersects the weapon roles with the aircraft roles.
            var aircraftRoles = definition.roleIdentity;
            aircraftRoles.antiAir = Mathf.Max(.75f, aircraftRoles.antiAir);
            aircraftRoles.antiMissile = Mathf.Max(1f, aircraftRoles.antiMissile);
            aircraftRoles.antiSurface = Mathf.Max(.75f, aircraftRoles.antiSurface);
            definition.roleIdentity = aircraftRoles;

            var upper = TuneInfo(donor.info, UpperInfoKey, "Thunder AA Guns", "Thunder AA",
                "Four upper guns with high-explosive proximity ammunition for tracked aircraft and missiles.",
                new RoleIdentity { antiAir = 1f, antiMissile = 1f, antiSurface = .32f },
                speedScale, engagement, travel);
            var lower = TuneInfo(donor.info, LowerInfoKey, "Blizzard Ground Guns", "Blizzard GND",
                "Four lower guns with heavy armor-piercing high-explosive ammunition for surface targets.",
                new RoleIdentity { antiAir = .72f, antiMissile = 1f, antiSurface = 1f },
                speedScale, engagement, travel);
            var forward = TuneInfo(donor.info, NoseInfoKey, "Rainstorm Nose CIWS", "Rainstorm Nose CIWS",
                "Forward close-in weapon system (CIWS) with four guns and high-explosive proximity ammunition. Tracked incoming missiles have priority.",
                new RoleIdentity { antiAir = 1f, antiMissile = 1f, antiSurface = .65f },
                speedScale, engagement, travel);
            var rear = TuneInfo(donor.info, RearInfoKey, "Rainstorm Tail CIWS", "Rainstorm Tail CIWS",
                "Aft close-in weapon system (CIWS) with four independently aimed guns and high-explosive proximity ammunition. Tracked incoming missiles have priority.",
                new RoleIdentity { antiAir = .80f, antiMissile = 1f, antiSurface = .62f },
                speedScale, engagement, travel);
            float previousAntiAirBlast = Mathf.Max(.65f, highExplosive.blastDamage);
            upper.blastDamage = previousAntiAirBlast * AntiAirBlastScale;
            foreach (var bank in new[] { forward, rear })
                bank.blastDamage = Mathf.Max(1f, highExplosive.blastDamage);
            // The stock hardened aircraft shelter has 1,550 armour. This Fortress-only profile retains
            // sufficient penetration after the native velocity-based reduction along its firing path.
            float previousGroundPierce = Mathf.Max(2500f, Mathf.Max(donor.info.pierceDamage, navalHeavy.pierceDamage));
            float previousGroundBlast = Mathf.Max(2f, navalHeavy.blastDamage);
            lower.pierceDamage = previousGroundPierce * GroundShellScale;
            lower.blastDamage = previousGroundBlast * GroundShellScale;
            lower.pK = Mathf.Max(lower.pK, navalHeavy.pK);
            var shelter = enc.buildings.FirstOrDefault(building => building != null && building.jsonKey == "shelter1");
            // CombatAI rejects an unsuitable armour tier before considering damage.
            // The native hardened shelter is tier 8, although its actual pierce armour
            // is already below this ammunition's penetration.
            lower.armorTierEffectiveness = Mathf.Max(shelter != null ? shelter.armorTier : 8f, navalHeavy.armorTierEffectiveness);
            float bulletLifetime = LifetimeForTravel(upper, travel);
            upper.fireInterval = 60f / mainFireRate;
            lower.fireInterval = 60f / groundFireRate;
            forward.fireInterval = 60f / noseFireRate;
            rear.fireInterval = 60f / rearFireRate;

            var manager = aircraft.weaponManager;
            var ammunition = AmmoMount(templates, BatteryKey, "Ammo", upper, RoundsPerTurret);
            BatteryFeeds.Add(lower, AmmoMount(templates, "DFB_Fortress_Ventral_Battery_Ammo",
                lower.weaponName, lower, RoundsPerTurret));
            BatteryFeeds.Add(forward, AmmoMount(templates, "DFB_Fortress_Nose_Battery_Ammo",
                forward.weaponName, forward, RoundsPerTurret));
            BatteryFeeds.Add(rear, AmmoMount(templates, RearPrefix + "Battery_Ammo",
                rear.weaponName, rear, RoundsPerTurret));
            ((INetworkDefinition)ammunition).LookupIndex = enc.IndexLookup.Count;
            enc.IndexLookup.Add(ammunition); enc.weaponMounts.Add(ammunition);
            Encyclopedia.WeaponLookup.Add(BatteryKey, ammunition);
            var battery = new HardpointSet { name = "Cannon ammo", precludingHardpointSets = new List<byte>(),
                weaponOptions = new List<WeaponMount> { ammunition }, hardpoints = new List<Hardpoint>() };
            int upperCount = 0, lowerCount = 0, forwardDefenceCount = 0, rearCount = 0;
            var structuralPart = aircraft.GetComponentsInChildren<UnitPart>(true)
                .First(p => p.parentUnit == aircraft && p.rb != null);
            var safety = aircraft.gameObject.AddComponent<FortressFireSafety>(); safety.Configure(aircraft, nodes);
            var model = AircraftRegistry.Model.Nodes;
            for (int i = 0; i < nodes.Length; i++)
            {
                var modelNode = model[i];
                bool aft = modelNode.Kind == RearYawKind;
                if (!aft && modelNode.Kind != 3) continue;
                var yaw = nodes[i];
                int pitchIndex = model.FindIndex(n => n.Parent == i && n.Kind == (aft ? RearPitchKind : 4));
                if (pitchIndex < 0) throw new InvalidOperationException("Turret pitch pivot is absent: " + yaw.name);
                var pitch = nodes[pitchIndex];
                bool ventral = yaw.name.StartsWith("Ventral_", StringComparison.Ordinal);
                bool nose = !aft && (yaw.name.EndsWith("_01_Yaw", StringComparison.Ordinal) ||
                                     yaw.name.EndsWith("_02_Yaw", StringComparison.Ordinal));
                if (nose) forwardDefenceCount++;
                var weaponInfo = aft ? rear : nose ? forward : ventral ? lower : upper;
                if (aft) rearCount++;
                else if (!nose && ventral) lowerCount++;
                else if (!nose) upperCount++;
                var gun = UnityEngine.Object.Instantiate(donor, pitch, false);
                gun.name = yaw.name + "_NativeGun"; gun.transform.localPosition = Vector3.zero; gun.transform.localRotation = Quaternion.identity;
                foreach (var r in gun.GetComponentsInChildren<Renderer>(true)) r.enabled = false;
                foreach (var c in gun.GetComponentsInChildren<Collider>(true)) c.enabled = false;
                Transform[] muzzles;
                if (aft)
                {
                    muzzles = nodes.Where((_, index) => model[index].Parent == pitchIndex && model[index].Kind == RearMuzzleKind).ToArray();
                    if (muzzles.Length != 2) throw new InvalidOperationException("Expected two aft model muzzle locators: " + yaw.name);
                }
                else
                {
                    const float scale = 100f / 2140f;
                    float size = Mathf.Abs(pitch.localPosition.z) / (17f * scale);
                    muzzles = new Transform[2];
                    for (int side = 0; side < muzzles.Length; side++)
                    {
                        var muzzle = new GameObject("DFB_Muzzle_" + side).transform;
                        muzzle.SetParent(pitch, false);
                        muzzle.localPosition = new Vector3((side == 0 ? -1 : 1) * 4.2f, 0, 55.2f) * size * scale;
                        muzzles[side] = muzzle;
                    }
                }
                gun.info = weaponInfo; gun.attachedUnit = aircraft; gun.velocityInherit = aircraft.rb;
                Set(gun, "magazineCapacity", RoundsPerTurret);
                Set(gun, "magazines", 0);
                Set(gun, "maxMagazines", 0);
                Set(gun, "fireRate", aft ? rearFireRate : nose ? noseFireRate : ventral ? groundFireRate : mainFireRate);
                Set(gun, "tracerColor", aft || nose ? pointDefenceTracer : ventral ? groundTracer : antiAirTracer);
                Set(gun, "tracerSize", aft || nose ? 3.4f : 2.8f);
                Set(gun, "tracerRatio", aft || nose ? 1 : 2);
                Set(gun, "bulletSelfDestruct", bulletLifetime);
                Set(gun, "bulletSpread", spread);
                Set(gun, "proximityTimer", weaponInfo != lower);
                Set(gun, "guidedProjectile", null);
                Set(gun, "muzzles", muzzles);
                var particleField = AccessTools.Field(typeof(Gun), "muzzleParticles");
                var sourceEffects = (ParticleSystem[])particleField.GetValue(gun);
                if (sourceEffects != null && sourceEffects.Length > 0)
                {
                    float flashScale = (aft || nose ? 1f : ventral ? 1.10f : 1.05f) *
                        (muzzleFlashSizeMultiplier?.Value ?? 1.65f);
                    var effects = new List<ParticleSystem>(sourceEffects.Length * muzzles.Length);
                    foreach (var sourceEffect in sourceEffects)
                    {
                        if (sourceEffect == null) continue;
                        if (IsMuzzleSmoke(sourceEffect))
                        {
                            if (sourceEffect.transform.IsChildOf(gun.transform))
                                sourceEffect.gameObject.SetActive(false);
                            continue;
                        }
                        // Fit the donor's flash to both Fortress barrels.
                        var perBarrel = new ParticleSystem[muzzles.Length];
                        for (int barrel = 0; barrel < muzzles.Length; barrel++)
                            perBarrel[barrel] = barrel == 0 && sourceEffect.transform.IsChildOf(gun.transform) ? sourceEffect :
                                UnityEngine.Object.Instantiate(sourceEffect, muzzles[barrel], false);
                        for (int barrel = 0; barrel < perBarrel.Length; barrel++)
                        {
                            var effect = perBarrel[barrel];
                            effect.transform.SetParent(muzzles[barrel], false);
                            effect.transform.SetLocalPositionAndRotation(Vector3.zero, Quaternion.identity);
                            foreach (var renderer in effect.GetComponentsInChildren<Renderer>(true)) renderer.enabled = true;
                            var main = effect.main;
                            main.startSizeMultiplier *= flashScale;
                            effects.Add(effect);
                        }
                    }
                    particleField.SetValue(gun, effects.ToArray());
                }
                Set(gun, "startLoaded", true); Set(gun, "heatEnabled", false);
                Set(gun, "recoilTransform", null); Set(gun, "spinTransform", null); Set(gun, "spinRate", 0f);
                var guard = gun.gameObject.AddComponent<FortressGunGuard>(); guard.Configure(safety, yaw, muzzles);
                var turret = yaw.gameObject.AddComponent<Turret>();
                Set(turret, "attachedUnit", aircraft); Set(turret, "targetAcquisitionMode", 3);
                Set(turret, "targetDetectors", new List<TargetDetector>());
                SeedStation(aircraft, gun, turret, weaponInfo);
                bool pointDefence = nose || aft;
                Set(turret, "aimSafetyWeapon", gun); Set(turret, "traverseRate", pointDefence ? 105f : 97f);
                Set(turret, "traverseRange", modelNode.Parameter > 0 ? modelNode.Parameter : 360f);
                Set(turret, "elevationRate", pointDefence ? 90f : 83f);
                Set(turret, "minElevation", aft ? RearMinimumPitch : ventral ? -85f : -5f);
                Set(turret, "maxElevation", aft ? model[pitchIndex].Parameter : ventral ? 5f : 85f); Set(turret, "elevationTransform", pitch);
                var coneAxis = new GameObject("DFB_Coverage_Hemisphere").transform;
                coneAxis.SetParent(yaw.parent, false); coneAxis.localPosition = yaw.localPosition;
                coneAxis.localRotation = aft ? modelNode.Rotation : Quaternion.LookRotation(ventral ? Vector3.down : Vector3.up, Vector3.forward);
                var cone = new FiringCone(); Set(cone, "transform", coneAxis); Set(cone, "coneAngle", 95f); Set(cone, "exclusion", false);
                Set(turret, "firingCones", new[] { cone });
                var solver = new AimSolver();
                Set(solver, "rakeAmount", 0f);
                Set(solver, "simulationInterval", pointDefence ? PointDefenceAimRefreshSeconds : MainAimRefreshSeconds);
                Set(solver, "correctShots", true);
                Set(turret, "aimSolver", solver);
                Set(turret, "targetAssessmentInterval", pointDefence ? .12f : .18f);
                Set(turret, "lockTime", pointDefence ? .10f : .13f);
                Set(turret, "onlyDefensive", false); Set(turret, "criticalParts", new[] { structuralPart });
                var hardpoint = new Hardpoint { transform = yaw, part = structuralPart, bayDoors = Array.Empty<BayDoor>(),
                    BuiltInWeapons = new Weapon[] { gun }, BuiltInTurrets = new[] { turret }, HardpointIndex = PayloadRegistry.PhysicalStoreCount };
                var pylonField = AccessTools.Field(typeof(Hardpoint), "pylonOptions");
                pylonField.SetValue(hardpoint, Array.CreateInstance(pylonField.FieldType.GetElementType(), 0));
                battery.hardpoints.Add(hardpoint);
            }
            if (upperCount != 4 || lowerCount != 4 || forwardDefenceCount != 4 || (rearCount != 0 && rearCount != 4))
                throw new InvalidOperationException("Expected four turrets per upper, lower and nose battery and zero or four aft turrets.");
            manager.hardpointSets = manager.hardpointSets.Concat(new[] { battery }).ToArray();
            var ammoMount = Loadout.Mount.FromWeaponMountSafe(ammunition);
            foreach (var loadout in FortressLoadouts.Presets(definition.aircraftParameters))
                loadout.mounts.Add(ammoMount);
            int rounds = battery.hardpoints.Count * RoundsPerTurret;
            Plugin.Log.LogInfo($"Fortress cannons: upper={upperCount};lower={lowerCount};nose={forwardDefenceCount};" +
                $"aft shared={rearCount};loadout slots={manager.hardpointSets.Length};rounds each={RoundsPerTurret};" +
                $"rounds total={rounds};full ammo mass kg={rounds * upper.massPerRound:F2};" +
                $"full ammo price={rounds * upper.costPerRound:F4};stock round price={donor.info.costPerRound:G6}.");
            Plugin.Log.LogInfo($"Fortress cannon ballistics: native_velocity={donor.info.muzzleVelocity:F1};speed_multiplier={speedScale:F2};" +
                $"velocity_m_s={upper.muzzleVelocity:F1};auto_range_m={engagement:F0};manual_range_m={upper.targetRequirements.maxRange:F0};nominal_travel_m={travel:F0};" +
                $"lifetime_s={bulletLifetime:F3};drag={upper.dragCoef:F4};native_spread_m_s={nativeSpread:F3};spread_m_s={spread:F3};" +
                $"proximity_HE={upper.blastDamage:F3};point_defense_HE={forward.blastDamage:F3};" +
                $"ground_AP={lower.pierceDamage:F2};ground_HE={lower.blastDamage:F3};ground_armor_rating={lower.armorTierEffectiveness:F1}.");
            Plugin.Log.LogInfo($"Fortress cannon roles: Thunder_rpm={mainFireRate:F0};Thunder_HE={previousAntiAirBlast:F3}->{upper.blastDamage:F3};" +
                $"Blizzard_rpm={mainFireRate:F0}->{groundFireRate:F0};Blizzard_AP={previousGroundPierce:F2}->{lower.pierceDamage:F2};" +
                $"Blizzard_HE={previousGroundBlast:F3}->{lower.blastDamage:F3};" +
                $"Rainstorm_nose_rpm={mainFireRate:F0}->{noseFireRate:F0};Rainstorm_aft_rpm={rearBaseRate:F0}->{rearFireRate:F0};" +
                $"tracer_luma_stock_scaled={TracerLuminance(stockTracer)*tracerBrightness:F2};" +
                $"tracer_luma_roles={TracerLuminance(antiAirTracer):F2}/{TracerLuminance(groundTracer):F2}/{TracerLuminance(pointDefenceTracer):F2};" +
                $"muzzle_flash_size_multiplier={muzzleFlashSizeMultiplier?.Value ?? 1.65f:F2}.");
        }

        private static float TracerLuminance(Color color) => .2126f * color.r + .7152f * color.g + .0722f * color.b;
        internal static bool IsMuzzleSmoke(ParticleSystem effect) =>
            effect.name.IndexOf("smoke", StringComparison.OrdinalIgnoreCase) >= 0;

        private static Color RoleTracer(Color stock, Color tint, float brightness)
        {
            float gain = TracerLuminance(stock) / TracerLuminance(tint) * brightness;
            return new Color(tint.r * gain, tint.g * gain, tint.b * gain, stock.a);
        }

        private static WeaponInfo TuneInfo(WeaponInfo donor, string key, string label, string shortLabel, string description,
            RoleIdentity roles, float speedScale, float range, float travel)
        {
            var info = UnityEngine.Object.Instantiate(donor);
            info.name = key;
            info.weaponName = label;
            info.shortName = shortLabel;
            info.description = $"{description} Manual engagement {travel/1000f:0.#} km. Automatic engagement {range/1000f:0.#} km.";
            info.effectiveness = roles;
            info.SetMassPerRound(roundMassKg?.Value ?? DefaultRoundMassKg);
            info.SetCostPerRound(donor.costPerRound * (roundCostScale?.Value ?? DefaultRoundCostScale));
            info.muzzleVelocity = donor.muzzleVelocity * speedScale;
            info.dragCoef = Mathf.Clamp(donor.dragCoef, .015f, .06f);
            // AimSolver and Gun must agree, including when the donor cached a speed already.
            info.maxSpeed = info.muzzleVelocity;
            var requirements = info.targetRequirements;
            requirements.minAltitude = -10000;
            requirements.maxAltitude = 30000;
            requirements.minRange = 30;
            requirements.maxRange = travel;
            requirements.maxSpeed = 1800;
            requirements.minIR = requirements.minRadar = requirements.minValue = requirements.minOwnerSpeed = 0;
            requirements.lineOfSight = true;
            info.targetRequirements = requirements;
            info.useWeaponDoors = false;
            return info;
        }

        internal static float LifetimeForTravel(WeaponInfo info, float range)
        {
            // Native BulletSim applies acceleration -drag * speed * velocity / muzzleVelocity.
            // Integrate the level-flight trajectory with the game's fixed step up to the requested range.
            const float dt = .02f;
            float distance = 0f, seconds = 0f;
            Vector3 velocity = Vector3.forward * info.muzzleVelocity;
            while (distance < range && seconds < 120f)
            {
                velocity.y -= 9.81f * dt * info.gravMult;
                velocity -= velocity.magnitude * velocity * (info.dragCoef * dt / info.muzzleVelocity);
                float step = velocity.z * dt;
                if (step <= 0f || velocity.sqrMagnitude < info.muzzleVelocity * info.muzzleVelocity * .02f)
                    break;
                if (distance + step >= range) return seconds + (range - distance) / velocity.z + dt;
                distance += step;
                seconds += dt;
            }
            return seconds;
        }

        private static WeaponMount AmmoMount(Transform templates, string key, string label, WeaponInfo info, int ammo)
        {
            var payload = new GameObject(key + "_Payload");
            payload.transform.SetParent(templates, false);
            var mount = ScriptableObject.CreateInstance<WeaponMount>();
            mount.name = key; mount.jsonKey = key; mount.mountName = label;
            mount.info = info; mount.prefab = payload; mount.GunAmmo = true; mount.ammo = ammo;
            mount.GearSafety = false; mount.GroundSafety = true; mount.sortWeapons = false;
            mount.emptyCost = 0f; mount.emptyMass = 0f; mount.mass = info.massPerRound * ammo;
            return mount;
        }

        private static void SeedStation(Aircraft aircraft, Gun gun, Turret turret, WeaponInfo info)
        {
            var seed = new WeaponStation(aircraft, false, false, true, false)
            {
                Weapons = new List<Weapon> { gun },
                Turrets = new List<Turret> { turret },
                WeaponInfo = info
            };
            Set(turret, "weaponStations", new[] { seed });
            Set(turret, "turretIndex", (byte)0);
        }

        internal static void SelectAftFeed(Hardpoint __instance, Aircraft aircraft, ref Loadout.Mount mount)
        {
            var weaponMount = mount.WeaponMount;
            // All Fortress batteries share one serialized slot. Native AttachToWeaponManager
            // merges per-turret seeds by WeaponInfo after WeaponManager clears its station list.
            if (aircraft == null || weaponMount == null || weaponMount.jsonKey != BatteryKey ||
                __instance.BuiltInWeapons?.Length != 1 || __instance.BuiltInTurrets?.Length != 1 ||
                !(__instance.BuiltInWeapons[0] is Gun gun) || __instance.BuiltInTurrets[0] == null)
                return;
            if (gun.info != null && BatteryFeeds.TryGetValue(gun.info, out var feed))
            {
                weaponMount = feed;
                mount = Loadout.Mount.FromWeaponMountSafe(feed);
            }

            // Clearing the aircraft's station list leaves each turret's previous merged station
            // intact. A fresh seed prevents native AssignTurret from adding the same mounts again.
            SeedStation(aircraft, gun, __instance.BuiltInTurrets[0], weaponMount.info);
        }

        internal static void MatchContinuousFeedAfterRearm(Gun __instance, ref int ___bulletsLoaded)
        {
            if (__instance.GetComponent<FortressGunGuard>() != null)
                // The native empty-to-rearmed path can load a whole magazine after a partial resupply.
                ___bulletsLoaded = __instance.GetAmmoTotal();
        }
    }

    public sealed class FortressGunGuard : MonoBehaviour
    {
        [SerializeField] private FortressFireSafety safety;
        [SerializeField] private Transform turretRoot;
        [SerializeField] private Transform[] muzzles;
        [SerializeField] private Transform aimOrigin;
        internal Transform AimOrigin => aimOrigin != null ? aimOrigin : transform;
        internal bool GeometryReady => safety != null && safety.GeometryReady;

        internal void Configure(FortressFireSafety owner, Transform yaw, Transform[] tips)
        {
            safety = owner; turretRoot = yaw; muzzles = tips;
            aimOrigin = new GameObject("DFB_Twin_Muzzle_Centre").transform;
            aimOrigin.SetParent(transform, false);
            aimOrigin.position = (tips[0].position + tips[1].position) * .5f;
        }
        internal bool Clear()
        {
            if (safety == null || muzzles == null) return false;
            var gun = GetComponent<Gun>();
            if (gun != null && gun.velocityInherit == null) gun.velocityInherit = safety.Body;
            foreach (var muzzle in muzzles) if (muzzle == null || !safety.ClearBore(muzzle.position, muzzle.forward, turretRoot)) return false;
            return true;
        }

        internal bool CanAimWithoutObstruction(Vector3 target)
        {
            if (safety == null || muzzles == null || turretRoot == null) return false;
            var turret = turretRoot.GetComponent<Turret>();
            if (turret == null || !turret.HasFiringCone(out var forward, out var angle)) return false;
            Vector3 direction = target - transform.position;
            if (Vector3.Angle(direction, forward) > angle - 1f) return false;
            var turn = Quaternion.FromToRotation(transform.forward, direction.normalized);
            foreach (var muzzle in muzzles)
            {
                if (muzzle == null) return false;
                var origin = transform.position + turn * (muzzle.position - transform.position);
                if (!safety.ClearBore(origin, turn * muzzle.forward, turretRoot)) return false;
            }
            return true;
        }
    }
}
