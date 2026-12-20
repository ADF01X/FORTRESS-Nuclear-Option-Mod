using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using HarmonyLib;
using NuclearOption.Networking;
using NuclearOption.SavedMission;
using UnityEngine;

namespace DFB.Fortress
{
    public sealed partial class RunwayProbe
    {
        private bool systemsSmokeVerified;
        // Inspect the actual spawned components without flying, firing or moving the player's controls.
        private void RecordLoadedSystems()
        {
            var plane = aircraft;
            if (plane == null || !IsPilotReviewScene()) return;
            bool nativeThrust = plane.GetMaxThrust(out float ratedThrust) &&
                Mathf.Approximately(ratedThrust, NativeFlightBaseline.RatedStaticThrustNewtons);
            bool baseCrossSection = Mathf.Approximately(plane.definition.radarSize, AircraftRegistry.BaseRadarCrossSection);
            Record("loaded_airframe_ratings", $"{(nativeThrust && baseCrossSection ? "PASS_NATIVE_THRUST_AND_RCS" : "FAIL")};" +
                $"rated_thrust_n={ratedThrust:F1};reference_mass_kg={NativeFlightBaseline.ReferenceThrustMassKg:F0};" +
                $"rcs_base={plane.definition.radarSize:F2};rcs_loaded={plane.RCS:F2}");
            var jammers = plane.weaponStations.Where(station => station.WeaponInfo?.name == FortressDirectionalJammers.InfoKey).ToArray();
            var pods = jammers.SelectMany(station => station.Weapons).OfType<JammingPod>().ToArray();
            var supports = pods.Select(pod => pod.GetComponent<FortressDirectionalJammerSupport>()).ToArray();
            var powerField = AccessTools.DeclaredField(typeof(JammingPod), "power");
            var supplyField = AccessTools.DeclaredField(typeof(JammingPod), "powerSupply");
            bool curvePass = pods.Length == FortressDirectionalJammers.PodCount && pods.All(pod =>
                FortressDirectionalJammers.RangeFalloff.GetValue(pod) is AnimationCurve curve &&
                Mathf.Approximately(curve.Evaluate(0f), FortressDirectionalJammers.PeakOutput) &&
                Mathf.Approximately(curve.Evaluate(50000f), FortressDirectionalJammers.MidRangeOutput) &&
                Mathf.Approximately(curve.Evaluate(FortressDirectionalJammers.RangeMetres), FortressDirectionalJammers.OuterEdgeOutput) &&
                Mathf.Approximately(curve.Evaluate(FortressDirectionalJammers.RangeMetres + 10f), 0f));
            bool podPass = jammers.Length == 1 && pods.Length == FortressDirectionalJammers.PodCount &&
                pods.Select(pod => pod.transform.position).Distinct().Count() == FortressDirectionalJammers.PodCount &&
                supports.All(support => support != null && support.CanOperate) &&
                pods.All(pod => pod.attachedUnit == plane && ReferenceEquals(supplyField.GetValue(pod), plane.GetPowerSupply()) &&
                    Mathf.Approximately((float)powerField.GetValue(pod), 13f)) &&
                jammers[0].WeaponInfo.jammer &&
                Mathf.Approximately(jammers[0].WeaponInfo.targetRequirements.maxRange, FortressDirectionalJammers.RangeMetres) &&
                Mathf.Approximately(jammers[0].WeaponInfo.massPerRound,0f) && curvePass &&
                plane.GetComponent<FortressAutomaticJammer>() != null;
            Record("loaded_directional_ecm", $"{(podPass ? "PASS_NATIVE_EIGHT_FORTRESS_ECM_EMITTERS" : "FAIL")};" +
                $"stations={jammers.Length};pods={pods.Length};operative_pods={supports.Count(support => support != null && support.CanOperate)};" +
                $"range_m={jammers.FirstOrDefault()?.WeaponInfo?.targetRequirements.maxRange:F0};falloff_profile={curvePass};" +
                $"automatic_controller={plane.GetComponent<FortressAutomaticJammer>() != null}");
            var keys = new[] { NativeBattery.UpperInfoKey, NativeBattery.LowerInfoKey, NativeBattery.NoseInfoKey, NativeBattery.RearInfoKey };
            bool allGunProfiles = nativeThrust && baseCrossSection;
            var ordered = plane.weaponStations;
            bool numbered = ordered.Select((station, index) => station.Number == index).All(value => value);
            bool bankOrder = ordered.Count >= 5 && keys.Select((key, index) => ordered[index].WeaponInfo?.name == key).All(value => value) &&
                ordered[4].WeaponInfo?.name == FortressDirectionalJammers.InfoKey;
            Record("loaded_weapon_order", $"{(numbered && bankOrder ? "PASS_NATIVE_NUMBERING_FOUR_BANKS_THEN_JAMMER" : "FAIL")};" +
                $"groups={string.Join("/", ordered.Select(station => station.WeaponInfo?.weaponName ?? "null"))};native_numbering={numbered}");
            if (bankOrder && plane.Player != null && plane.Player.IsLocalPlayer &&
                Array.IndexOf(Environment.GetCommandLineArgs(), "-fortress-systems-smoke-only") >= 0)
            {
                var manager = plane.weaponManager;
                byte originalStation = manager.currentWeaponStation.Number;
                plane.SetActiveStation(0);
                for (int index = 0; index < 4; index++) manager.NextWeaponStation();
                bool selectable = manager.currentWeaponStation == jammers.SingleOrDefault();
                plane.SetActiveStation(originalStation);
                Record("jammer_wheel_selection", selectable ? "PASS_NATIVE_NEXT_STATION_SELECTS_JAMMER" : "FAIL");
                podPass &= selectable;
            }
            var gunSpeed = AccessTools.Field(typeof(Gun), "muzzleVelocity");
            var gunAimSolver = AccessTools.Field(typeof(Turret), "aimSolver");
            var aimRefresh = AccessTools.Field(typeof(AimSolver), "simulationInterval");
            foreach (var key in keys)
            {
                var station = plane.weaponStations.FirstOrDefault(bank => bank.WeaponInfo?.name == key);
                var guns = station?.Weapons.OfType<Gun>().ToArray() ?? Array.Empty<Gun>();
                float rate = guns.Length > 0 ? (float)AccessTools.Field(typeof(Gun), "fireRate").GetValue(guns[0]) : 0f;
                bool proximity = guns.Length > 0 && (bool)AccessTools.Field(typeof(Gun), "proximityTimer").GetValue(guns[0]);
                var color = guns.Length > 0 ? (Color)AccessTools.Field(typeof(Gun), "tracerColor").GetValue(guns[0]) : Color.clear;
                var effects = guns.SelectMany(gun => (ParticleSystem[])AccessTools.Field(typeof(Gun), "muzzleParticles").GetValue(gun)).ToArray();
                var smoke = effects.Where(effect => effect != null && NativeBattery.IsMuzzleSmoke(effect)).ToArray();
                var flashes = effects.Where(effect => effect != null && !NativeBattery.IsMuzzleSmoke(effect)).ToArray();
                bool pass = guns.Length == 4 && guns.All(gun => gun.GetFullAmmo() == NativeBattery.RoundsPerTurret) && rate > 0f &&
                    proximity == (key != NativeBattery.LowerInfoKey);
                var reserve = AccessTools.Field(typeof(Gun), "maxMagazines");
                bool continuousFeed = guns.Length == 4 && guns.All(gun =>
                    (int)reserve.GetValue(gun) == 0 &&
                    gun.GetAmmoLoaded() == NativeBattery.RoundsPerTurret &&
                    gun.GetAmmoTotal() == NativeBattery.RoundsPerTurret);
                pass &= continuousFeed;
                bool pointDefence = key == NativeBattery.NoseInfoKey || key == NativeBattery.RearInfoKey;
                float expectedInterval = pointDefence ? NativeBattery.PointDefenceAimRefreshSeconds : NativeBattery.MainAimRefreshSeconds;
                bool ballisticsMatch = guns.Length == 4 && guns.All(gun => gun.info.muzzleVelocity > 0f &&
                    Mathf.Approximately((float)gunSpeed.GetValue(gun), gun.info.muzzleVelocity) &&
                    Mathf.Approximately(gun.info.GetMaxSpeed(), gun.info.muzzleVelocity));
                var turrets = station?.Turrets;
                bool individualAim = turrets?.Count == 4 && turrets.All(turret =>
                    gunAimSolver.GetValue(turret) is AimSolver solver &&
                    Mathf.Approximately((float)aimRefresh.GetValue(solver), expectedInterval) &&
                    turret.GetWeapon() is Gun gun && gun.GetComponent<FortressGunGuard>() is FortressGunGuard guard &&
                    guard.AimOrigin != gun.transform && guard.AimOrigin.IsChildOf(gun.transform)) &&
                    turrets.Select(turret => ((Gun)turret.GetWeapon()).GetComponent<FortressGunGuard>().AimOrigin).Distinct().Count() == 4;
                pass &= ballisticsMatch && individualAim;
                if (pointDefence) pass &= color.g > color.r * 5f && color.b < .1f;
                pass &= flashes.Length == 8 && smoke.Length == 0 &&
                    flashes.All(effect => effect.main.startSizeMultiplier > 0f);
                allGunProfiles &= pass;
                Record("loaded_cannon_profile", $"{(pass ? "PASS_NATIVE_GUN_FIELDS" : "FAIL")};bank={key};name={station?.WeaponInfo?.weaponName};" +
                    $"guns={guns.Length};rpm={rate:F0};rounds_per_turret={guns.FirstOrDefault()?.GetFullAmmo()};" +
                    $"near_fuse={proximity};continuous_feed={continuousFeed};" +
                    $"ballistics_match={ballisticsMatch};individual_aim={individualAim};aim_refresh_s={expectedInterval:F2};" +
                    $"pierce={station?.WeaponInfo?.pierceDamage:F3};blast={station?.WeaponInfo?.blastDamage:F3};" +
                    $"tracer_hdr={color.r:F2},{color.g:F2},{color.b:F2};" +
                    $"velocity_m_s={station?.WeaponInfo?.muzzleVelocity:F0};flash_size={flashes.FirstOrDefault()?.main.startSizeMultiplier:F3};" +
                    $"smoke_size={smoke.FirstOrDefault()?.main.startSizeMultiplier:F3};flash_emitters={flashes.Length};smoke_emitters={smoke.Length}");
            }
            var clusterMount = plane.weaponManager.hardpointSets[0].weaponOptions.FirstOrDefault(PayloadRegistry.IsOneTonConventionalMount);
            var dispenser = clusterMount?.info?.weaponPrefab?.GetComponent<SubmunitionDispenser>();
            var anchors = dispenser == null ? null : AccessTools.Field(typeof(SubmunitionDispenser), "submunitions").GetValue(dispenser) as GameObject[];
            Record("loaded_cluster_store", $"{(anchors?.Length == FortressClusterStore.SubmunitionCount ? "PASS_NATIVE_DISPENSER_FIELDS" : "FAIL")};" +
                $"anchors={anchors?.Length};target_area_radius_m={FortressClusterStore.TargetAreaRadiusM};actual_emission_not_tested=True");
            var bay = plane.weaponManager.hardpointSets[0];
            var available = new System.Collections.Generic.List<WeaponMount>();
            WeaponChecker.GetAvailableWeaponsNonAlloc(plane.Player, bay, plan.Airbase, plane.NetworkHQ, false, available);
            bool bothBombs = available.Any(PayloadRegistry.IsOneTonNuclearMount) && available.Any(PayloadRegistry.IsOneTonConventionalMount);
            Record("loaded_bay_available_options", $"{(bothBombs ? "PASS_NATIVE_BOTH_CUSTOM_BOMB_OPTIONS" : "FAIL")};" +
                $"options={string.Join("/",available.Select(mount => mount.mountName))};airbase_warheads={plan.Airbase.GetWarheads()};" +
                $"native_strategic_allowed={MissionManager.AllowStrategic()}");
            var customStores = bay.weaponOptions.Where(mount => PayloadRegistry.IsOneTonNuclearMount(mount) ||
                PayloadRegistry.IsOneTonConventionalMount(mount)).Select(mount => mount.info.weaponPrefab.GetComponent<FortressBombDynamics>()).ToArray();
            bool customStoreHealth = customStores.Length == 2 && customStores.All(store => store != null &&
                Mathf.Approximately(store.CurrentHitPoints, FortressBombDynamics.StoreHitPoints));
            Record("loaded_custom_store_hp", $"{(customStoreHealth ? "PASS_TWO_FORTRESS_STORE_PROFILES" : "FAIL")};" +
                $"hp={string.Join(",", customStores.Select(store => store?.CurrentHitPoints.ToString("F0") ?? "missing"))}");
            var bayStation = plane.weaponStations.FirstOrDefault(station => station.WeaponInfo == bay.mount.WeaponMount?.info);
            var loadCount = bayStation?.Weapons.OfType<MountedMissile>().Count(store => store.GetAmmoLoaded() == 1) ?? 0;
            var payloadLength = PayloadRegistry.Measure(bay.mount.WeaponMount)?.size.z ?? 0f;
            bool eightLoaded = bay.hardpoints.Count == PayloadRegistry.BayMountCount &&
                loadCount == PayloadRegistry.BayMountCount && bayStation?.Ammo == PayloadRegistry.BayMountCount &&
                payloadLength > 3.54f && payloadLength < 3.66f;
            Record("loaded_eight_bay", $"{(eightLoaded ? "PASS_NATIVE_EIGHT_STORES" : "FAIL")};" +
                $"mounts={bay.hardpoints.Count};loaded={loadCount};ammo={bayStation?.Ammo};store_length_m={payloadLength:F3}");
            systemsSmokeVerified = podPass && numbered && bankOrder && allGunProfiles && bothBombs && eightLoaded && customStoreHealth &&
                anchors?.Length == FortressClusterStore.SubmunitionCount;
            Record("single_dll_assets", $"embedded_resources={typeof(Plugin).Assembly.GetManifestResourceNames().Length};" +
                $"external_assets_folder_present={System.IO.Directory.Exists(System.IO.Path.Combine(Plugin.DirectoryPath, "Assets"))};" +
                $"model_sha256={Plugin.AssetDigest()}");
        }

        private IEnumerator ReviewNoseDoorPocket(Aircraft parked)
        {
            if (!IsUnownedReviewAircraft(parked)) yield break;
            var nativeDoors = AccessTools.DeclaredField(typeof(LandingGear), "gearDoors");
            var gears = parked.GetComponent<FortressGearStrength>()?.Gears ?? parked.GetComponentsInChildren<LandingGear>(true);
            var nativeLeaves = gears.Where(gear => gear != null)
                .SelectMany(gear => (List<LandingGear.GearDoor>)nativeDoors.GetValue(gear))
                .Where(door => door.transform != null).ToArray();
            var doors = nativeLeaves.Where(door => door.transform.GetComponent<FortressNoseDoorSlide>() != null).ToArray();
            if (doors.Length != 2)
            {
                Record("native_nose_pocket_doors", $"FAIL;native_sliding_leaves={doors.Length};" +
                    $"native_mounts={gears.Length};native_door_names={string.Join(",", nativeLeaves.Select(door => door.transform.name))}");
                yield break;
            }
            var actuators = doors.Select(door => door.transform.GetComponent<FortressNoseDoorSlide>()).ToArray();
            try
            {
                foreach (var door in doors) door.Animate(0f);
                yield return new WaitForEndOfFrame();
                bool closed = actuators.All(actuator => Quaternion.Angle(actuator.Panel.localRotation, Quaternion.identity) < .1f &&
                    Vector3.Distance(actuator.Panel.localPosition, actuator.ClosedPosition) < .001f);
                foreach (var door in doors) door.Animate(.21f);
                yield return new WaitForEndOfFrame();
                bool lift = actuators.All(actuator => actuator.Panel.localPosition.y > actuator.ClosedPosition.y + .14f &&
                    Mathf.Abs(actuator.Panel.localPosition.x - actuator.ClosedPosition.x) < .002f);
                foreach (var door in doors) door.Animate(1f);
                yield return new WaitForEndOfFrame();
                bool seated = actuators.All(actuator => Vector3.Distance(actuator.Panel.localPosition, actuator.StowedPosition) < .001f &&
                    Mathf.Abs(actuator.Panel.localPosition.x - actuator.ClosedPosition.x) > 1.5f);
                Record("native_nose_pocket_doors", $"{(closed && lift && seated ? "PASS_NATIVE_TWO_INBOARD_STOWING_LEAVES" : "FAIL")};" +
                    $"closed={closed};lift_before_slide={lift};seated_inside={seated}");
            }
            finally
            {
                foreach (var door in doors) door.Animate(1f);
            }
        }

        private IEnumerator ReviewAutomaticDirectionalEcm(Aircraft parked)
        {
            var station = parked.weaponStations.FirstOrDefault(weapons =>
                weapons.WeaponInfo?.name == FortressDirectionalJammers.InfoKey);
            var original = parked.weaponManager.currentWeaponStation;
            var hostile = FactionRegistry.HqFromName("Primeva");
            var source = Encyclopedia.i.aircraft.FirstOrDefault(type => type.jsonKey == "Fighter1")?.unitPrefab;
            var aircraft = source?.GetComponent<Aircraft>();
            var sensor = parked.radar;
            if (!IsUnownedReviewAircraft(parked) || station == null || original == null || hostile == null ||
                parked.NetworkHQ == hostile || aircraft?.radar == null || sensor == null)
            {
                Record("native_directional_ecm_auto", "FAIL;isolated radar, station or target fixture unavailable");
                yield break;
            }

            Vector3 origin = parked.transform.position;
            Vector3 heading = Quaternion.AngleAxis(35f, Vector3.up) * parked.transform.forward;
            Vector3 location = default;
            foreach (float bearing in new[] { 0f, 40f, -40f, 90f, -90f, 180f })
            {
                var candidate = origin + Quaternion.AngleAxis(bearing, Vector3.up) * heading * 72000f + Vector3.up * 9500f;
                if (Physics.Linecast(origin, candidate, PhysicsLayers.StaticsMask, QueryTriggerInteraction.Ignore)) continue;
                location = candidate;
                break;
            }
            if (location == default)
            {
                Record("native_directional_ecm_auto", "FAIL;no clear long-range test bearing");
                yield break;
            }

            var loadout = FortressLoadouts.Empty(aircraft.weaponManager.hardpointSets.Length);
            var contact = Spawner.i.SpawnAircraft(null, source, loadout, .55f, default, location.ToGlobalPosition(),
                Quaternion.LookRotation(heading), heading * 190f, null, hostile, "DFB isolated directional ECM review", .30f, .70f);
            int pulses = 0;
            float peak = 0f;
            Action<Unit.JamEventArgs> listen = evt =>
            {
                if (evt.jammingUnit != parked || evt.jamAmount <= 0f) return;
                pulses++;
                peak = Mathf.Max(peak, evt.jamAmount);
            };
            try
            {
                if (contact?.radar == null)
                {
                    Record("native_directional_ecm_auto", "FAIL;native target radar did not initialize");
                    yield break;
                }
                if (contact.autopilot != null) contact.autopilot.enabled = false;
                foreach (var pilot in contact.pilots) if (pilot != null) pilot.SwitchState(null);
                contact.radar.activated = true;
                contact.onJam += listen;
                parked.GetPowerSupply().SetFullyCharged();
                parked.weaponManager.SetActiveStation(0);
                float nextTrack = 0f, deadline = Time.realtimeSinceStartup + 8f;
                while (IsUnownedReviewAircraft(parked) && !contact.disabled && pulses < 8 && Time.realtimeSinceStartup < deadline)
                {
                    if (Time.time >= nextTrack)
                    {
                        // Provide a native tracked contact so the check isolates jammer selection and range.
                        sensor.DetectTarget(contact);
                        nextTrack = Time.time + .45f;
                    }
                    yield return null;
                }

                float distance = (contact.GlobalPosition() - parked.GlobalPosition()).magnitude;
                bool tracked = parked.NetworkHQ.IsTargetBeingTracked(contact);
                parked.weaponManager.SetActiveStation(station.Number);
                yield return new WaitForSeconds(.35f);
                int afterSelecting = pulses;
                yield return new WaitForSeconds(.45f);
                bool manualOverride = pulses == afterSelecting;
                bool passed = pulses > 0 && peak > .1f && tracked && distance > 50000f && manualOverride;
                Record("native_directional_ecm_auto", $"{(passed ? "PASS_NATIVE_AUTO_JAM_BEYOND_STOCK_RANGE" : "FAIL")};" +
                    $"range_m={distance:F0};seeded_native_track={tracked};native_jam_events={pulses};peak={peak:F3};manual_override={manualOverride}");
            }
            finally
            {
                if (IsUnownedReviewAircraft(parked)) parked.weaponManager.SetActiveStation(original.Number);
                if (contact != null && contact.IsServer && contact.Player == null && contact.Identity != null)
                {
                    contact.onJam -= listen;
                    NetworkManagerNuclearOption.i.ServerObjectManager.Destroy(contact.Identity);
                }
            }
        }
    }
}
