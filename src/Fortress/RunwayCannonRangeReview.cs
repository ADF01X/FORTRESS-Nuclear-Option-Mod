using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using HarmonyLib;
using NuclearOption.Networking;
using NuclearOption.SavedMission;
using TMPro;
using UnityEngine;
using UnityEngine.UI;

namespace DFB.Fortress
{
    public sealed partial class RunwayProbe
    {
        private static readonly System.Reflection.FieldInfo TurretUiPrefab = AccessTools.Field(typeof(CombatHUD), "TurretUI");
        private static readonly System.Reflection.FieldInfo TurretHudHint = AccessTools.Field(typeof(HUDTurretState), "hint");
        private static readonly System.Reflection.FieldInfo RangeGunMuzzles = AccessTools.Field(typeof(Gun), "muzzles");
        private static readonly System.Reflection.FieldInfo RangeGunUsesProximity = AccessTools.Field(typeof(Gun), "proximityTimer");

        private Aircraft SpawnManualRangeContact(Aircraft fixture, FactionHQ enemy, WeaponStation station, float distance,
            Vector3 sensorPosition, bool aimable)
        {
            var definition = ReviewAircraftDefinition();
            if (definition == null) return null;
            var template = definition.unitPrefab.GetComponent<Aircraft>();
            int slots = template.weaponManager.hardpointSets.Length;
            var loadout = FortressLoadouts.Empty(slots);
            Vector3 flight = Vector3.ProjectOnPlane(fixture.transform.forward, Vector3.up).normalized;
            bool aft = station.WeaponInfo.name == NativeBattery.RearInfoKey;
            bool lower = station.WeaponInfo.name == NativeBattery.LowerInfoKey;
            var heights = !aimable ? new[] { 4900f, 6100f, 7200f, 3100f } : lower
                ? new[] { 350f, 150f, -140f, 800f, 1200f, 1750f }
                : new[] { 3200f, 4250f, 2500f, 1700f, 1100f, 430f };
            var bearings = aimable && aft ? new[] { 0f, -15f, 15f, -30f, 30f, -45f, 45f }
                : new[] { -18f, 18f, 0f, 35f, -35f, -65f, 65f, 90f, -90f, 150f, -150f, 180f };
            foreach (float height in heights)
            foreach (float turn in bearings)
            {
                if (Mathf.Abs(height) >= distance) continue;
                var bearing = Quaternion.AngleAxis(turn, Vector3.up) * (aimable && aft ? -flight : flight);
                var position = fixture.transform.position + bearing * Mathf.Sqrt(distance * distance - height * height) + Vector3.up * height;
                if (position.GlobalY() < 220f || BombTestTerrainClearance(position) < 150f ||
                    Physics.Linecast(sensorPosition, position, PhysicsLayers.StaticsMask, QueryTriggerInteraction.Ignore) ||
                    (aimable && !AnyTurretCanAim(station, position))) continue;
                var result = Spawner.i.SpawnAircraft(null, definition.unitPrefab, loadout, .35f, default, position.ToGlobalPosition(),
                    Quaternion.LookRotation(flight, Vector3.up), flight * Mathf.Clamp(fixture.speed, 70f, 150f), null, enemy,
                    aimable ? $"DFB isolated manual cannon station {station.Number}" : "DFB isolated gun HUD outer range", .15f, .75f);
                if (result != null && result.Player == null)
                {
                    if (result.autopilot != null) result.autopilot.enabled = false;
                    foreach (var pilot in result.pilots) if (pilot != null) pilot.SwitchState(null);
                }
                return result;
            }
            return null;
        }

        private IEnumerator VerifyNativeCannonRanges(Aircraft fixture, WeaponStation[] previousBatteries, Action<bool> completed)
        {
            var manager = fixture.weaponManager;
            // The preceding wing-loadout trial recreates the native weapon stations.
            var bankKeys = new[] { NativeBattery.UpperInfoKey, NativeBattery.LowerInfoKey,
                NativeBattery.NoseInfoKey, NativeBattery.RearInfoKey };
            var loaded = fixture.weaponStations.Where(bank => bankKeys.Contains(bank.WeaponInfo?.name)).ToArray();
            var batteries = bankKeys.Select(key => loaded.FirstOrDefault(bank => bank.WeaponInfo.name == key)).ToArray();
            var combatHud = SceneSingleton<CombatHUD>.i;
            var flightHud = SceneSingleton<FlightHud>.i;
            var prefab = combatHud == null ? null : TurretUiPrefab?.GetValue(combatHud) as GameObject;
            var own = fixture.NetworkHQ;
            var enemy = FactionRegistry.HQLookup.Values.FirstOrDefault(hq => hq != null && hq != own &&
                hq.faction != null && !FactionHelper.EmptyOrNoFactionOrNeutral(hq.faction.factionName));
            float manual = NativeBattery.ProjectileTravelMeters, automatic = NativeBattery.AutomaticRangeMeters;
            bool Valid() => IsUnownedReviewAircraft(fixture) && !fixture.disabled && fixture.rb != null;
            bool Current(WeaponStation bank) => bank != null && bank.Number < fixture.weaponStations.Count &&
                ReferenceEquals(fixture.weaponStations[bank.Number], bank);
            if (!Valid() || prefab == null || flightHud == null || enemy == null || loaded.Length != bankKeys.Length ||
                RangeGunMuzzles?.FieldType != typeof(Transform[]) || RangeGunUsesProximity?.FieldType != typeof(bool) ||
                batteries.Any(bank => !Current(bank) || bank.TurretCount() != 4 || bank.Weapons.Count != 4 ||
                    bank.Weapons.Any(weapon => !(weapon is Gun) || weapon.info != bank.WeaponInfo) ||
                    bank.WeaponInfo.targetRequirements.maxRange != manual) || !Mathf.Approximately(automatic, manual) ||
                Camera.main == null)
            {
                Record("native_cannon_ranges", "FAIL; actual local fixture, native HUD prefab or matching shared cannon ranges unavailable");
                completed(false);
                yield break;
            }
            int rebound = batteries.Count(bank => !previousBatteries.Contains(bank));
            float inRange = manual * .8f;
            var original = manager.currentWeaponStation;
            var originalTargets = manager.GetTargetList().ToArray();
            var observe = FortressGunCollision.ReviewObserver;
            var trigger = FortressAutomaticBattery.ReviewTrigger;
            var detector = fixture.GetComponentsInChildren<TargetDetector>(true).Where(sensor => sensor.activated &&
                sensor.IsOperational() && sensor.GetAttachedUnit() == fixture && sensor.GetScanPoint() != null).ToArray();
            var optical = detector.OfType<FortressOpticalDetector>().FirstOrDefault();
            if (optical == null || own == null || NativeSensorSearch == null)
            {
                Record("native_cannon_ranges", "FAIL;no valid native optical scanner or own faction tracking");
                completed(false);
                yield break;
            }
            float nextScan = 0f;
            void Scan()
            {
                if (Time.time < nextScan) return;
                foreach (var sensor in detector) if (sensor != null && sensor.IsOperational()) NativeSensorSearch.Invoke(sensor, null);
                nextScan = Time.time + .32f;
            }
            void Despawn(Aircraft target)
            {
                if (target != null && target.IsServer && target.Player == null && target.Identity != null && target.NetworkHQ == enemy)
                    NetworkManagerNuclearOption.i.ServerObjectManager.Destroy(target.Identity);
            }
            bool Tracked(Unit target) => target != null && !target.disabled && target.NetworkHQ == enemy &&
                own.GetTrackingData(target.persistentID) != null && own.IsTargetBeingTracked(target) &&
                own.TryGetKnownPosition(target, out var known) && (known - target.GlobalPosition()).magnitude < 300f;
            float Distance(Unit target) => target == null ? 0f : (target.GlobalPosition() - fixture.GlobalPosition()).magnitude;
            float Altitude(Unit target) => target == null ? float.NaN : target.transform.position.GlobalY();
            var previousWaterline = flightHud.waterline.enabled;
            var previousVectorScale = flightHud.velocityVector.transform.localScale;
            var previousVectorColor = flightHud.velocityVector.color;
            var hudRoot = new GameObject("DFB temporary native gun range review", typeof(RectTransform));
            // Keep the real stock widget offscreen while exercising its actual hint logic.
            hudRoot.transform.SetParent(flightHud.GetHUDCenter(), false);
            hudRoot.transform.localPosition = new Vector3(16000f, -16000f, 0f);
            var marker = new GameObject("DFB range target designator", typeof(RectTransform), typeof(Image));
            marker.transform.SetParent(hudRoot.transform, false);
            Aircraft inside = null, outside = null;
            int passed = 0;
            try
            {
                outside = SpawnManualRangeContact(fixture, enemy, batteries[0], manual * 1.08f,
                    optical.GetScanPoint().position, false);
                if (outside == null) yield break;
                float farBy = Time.realtimeSinceStartup + 6f;
                while (Valid() && outside != null && !Tracked(outside) && Time.realtimeSinceStartup < farBy)
                {
                    Scan();
                    yield return new WaitForFixedUpdate();
                }
                foreach (var station in batteries)
                {
                    if (!Valid() || !Current(station)) break;
                    manager.ClearTargetList();
                    var fallback = fixture.weaponStations.FirstOrDefault(bank => !bank.WeaponInfo.gun);
                    if (fallback == null) break;
                    manager.SetActiveStation(fallback.Number);
                    inside = SpawnManualRangeContact(fixture, enemy, station, inRange, optical.GetScanPoint().position, true);
                    if (inside == null)
                    {
                        Record("native_cannon_range_bank", $"FAIL;bank={station.WeaponInfo.name};no_clear_20km_test_contact=True");
                        continue;
                    }
                    float knownBy = Time.realtimeSinceStartup + 6f;
                    while (Valid() && inside != null && (!Tracked(inside) || !Tracked(outside)) && Time.realtimeSinceStartup < knownBy)
                    {
                        Scan();
                        yield return new WaitForFixedUpdate();
                    }
                    if (!Tracked(inside) || !Tracked(outside) || !Valid())
                    {
                        Record("native_cannon_range_bank", $"FAIL;bank={station.WeaponInfo.name};inside_tracked={Tracked(inside)};outside_tracked={Tracked(outside)};" +
                            $"inside_m={Distance(inside):F0};outside_m={Distance(outside):F0};inside_alt_m={Altitude(inside):F0};" +
                            $"outside_alt_m={Altitude(outside):F0};native_scanners={detector.Length}");
                        Despawn(inside);
                        inside = null;
                        continue;
                    }
                    var widget = Instantiate(prefab, hudRoot.transform).GetComponent<HUDTurretState>();
                    widget.SetHUDWeaponState(marker.GetComponent<Image>(), fixture, station);
                    var hint = TurretHudHint.GetValue(widget) as TMP_Text;
                    widget.UpdateWeaponDisplay(fixture, new List<Unit> { outside });
                    bool hudOutside = Distance(outside) > manual && hint?.text == "OUT OF RANGE";
                    widget.UpdateWeaponDisplay(fixture, new List<Unit> { inside });
                    bool hudInside = hint?.text == "";
                    Destroy(widget.gameObject);

                    int ammo = station.Ammo, autoTriggers = 0;
                    var barrels = station.Weapons.Cast<Gun>().Select(gun => (Gun: gun, Reserve: gun.GetAmmoTotal(),
                        Loaded: gun.GetAmmoLoaded())).ToArray();
                    var muzzleSources = new Dictionary<Transform, (Gun Gun, bool Proximity)>();
                    foreach (var barrel in barrels)
                    {
                        var muzzles = (Transform[])RangeGunMuzzles.GetValue(barrel.Gun);
                        bool proximity = (bool)RangeGunUsesProximity.GetValue(barrel.Gun);
                        if (muzzles == null) continue;
                        foreach (var muzzle in muzzles)
                            if (muzzle != null) muzzleSources[muzzle] = (barrel.Gun, proximity);
                    }
                    FortressAutomaticBattery.ReviewTrigger = (gun, target) =>
                    {
                        if (gun.attachedUnit == fixture && gun.info == station.WeaponInfo && target == inside) autoTriggers++;
                    };
                    var turrets = station.Turrets.Where(turret => turret != null).ToArray();
                    bool CanTrigger(Turret turret, Gun gun) => turret.GetTarget() == inside &&
                        !gun.Safety && gun.GetComponent<FortressGunGuard>()?.Clear() == true;
                    bool aligned() => turrets.Any(turret => turret.GetWeapon() is Gun gun && CanTrigger(turret, gun));
                    var start = Time.realtimeSinceStartup;
                    bool initiallyAcquired = false;
                    while (Valid() && Tracked(inside) && Time.realtimeSinceStartup - start < .65f)
                    {
                        Scan();
                        initiallyAcquired |= turrets.Any(turret => turret.GetTarget() == inside);
                        yield return new WaitForFixedUpdate();
                    }
                    // Exercise the final automatic trigger at the same shared range
                    // used by the native manual weapon and its HUD range hint.
                    float alignedSince = -1f, automaticBy = Time.realtimeSinceStartup + 4.5f;
                    while (Valid() && Tracked(inside) && Time.realtimeSinceStartup < automaticBy)
                    {
                        Scan();
                        foreach (var turret in turrets)
                            if (turret.GetTarget() != inside) turret.SetTarget(inside.persistentID, station.Number);
                        if (aligned())
                        {
                            if (alignedSince < 0f) alignedSince = Time.realtimeSinceStartup;
                            if (Time.realtimeSinceStartup - alignedSince > .3f) break;
                        }
                        yield return new WaitForFixedUpdate();
                    }
                    bool autoAllowed = autoTriggers > 0 && station.Ammo < ammo;
                    ammo = station.Ammo;
                    barrels = station.Weapons.Cast<Gun>().Select(gun => (Gun: gun, Reserve: gun.GetAmmoTotal(),
                        Loaded: gun.GetAmmoLoaded())).ToArray();
                    manager.SetActiveStation(station.Number);
                    foreach (var turret in turrets) turret.SetManual(true);
                    manager.AddTargetList(inside);
                    // The review aircraft lacks a player input device. Use the same
                    // native selected-weapon trigger and synchronized target assignment.
                    var projectiles = new HashSet<BulletSim.Bullet>();
                    var alignedManualGuns = new HashSet<Gun>();
                    int freshMuzzleRounds = 0, ordinaryRounds = 0;
                    FortressGunCollision.ReviewObserver = trace =>
                    {
                        if (trace.Muzzle == null || trace.Owner != fixture || trace.Info != station.WeaponInfo ||
                            !muzzleSources.TryGetValue(trace.Muzzle, out var source)) return;
                        freshMuzzleRounds++;
                        // The stock simulator copies only the proximity-fuse target to a bullet.
                        // An ordinary shell retains the locked target on its source gun instead.
                        if (!alignedManualGuns.Contains(source.Gun) || source.Gun.GetTarget() != inside ||
                            (source.Proximity ? trace.Round.target != inside : trace.Round.target != null)) return;
                        if (projectiles.Add(trace.Round) && !source.Proximity) ordinaryRounds++;
                    };
                    float fireBy = Time.realtimeSinceStartup + 4.5f;
                    bool locked = false;
                    int manualTriggers = 0;
                    bool Selected() => Current(station) && ReferenceEquals(manager.currentWeaponStation, station);
                    while (Valid() && Selected() && Tracked(inside) && Time.realtimeSinceStartup < fireBy)
                    {
                        Scan();
                        locked |= manager.CheckIsTarget(inside) && turrets.Any(turret => turret.GetTarget() == inside);
                        if (locked && station.Ammo == ammo)
                        {
                            bool clearForTrigger = false;
                            foreach (var turret in turrets)
                            {
                                if (!(turret.GetWeapon() is Gun gun) || !CanTrigger(turret, gun)) continue;
                                alignedManualGuns.Add(gun);
                                clearForTrigger = true;
                            }
                            if (clearForTrigger)
                            {
                                manager.Fire();
                                manualTriggers++;
                            }
                        }
                        if (station.Ammo < ammo && projectiles.Count > 0 &&
                            barrels.Any(entry => entry.Gun.GetAmmoTotal() < entry.Reserve && entry.Gun.GetAmmoLoaded() < entry.Loaded)) break;
                        yield return new WaitForFixedUpdate();
                    }
                    float distance = Distance(inside);
                    int manualRounds = ammo - station.Ammo;
                    int reserveDebit = barrels.Sum(entry => entry.Reserve - entry.Gun.GetAmmoTotal());
                    int magazineDebit = barrels.Sum(entry => entry.Loaded - entry.Gun.GetAmmoLoaded());
                    bool result = Valid() && Selected() && locked && autoAllowed && alignedSince >= 0f && hudInside && hudOutside &&
                        distance <= automatic && distance <= manual && manualTriggers > 0 && manualRounds > 0 &&
                        reserveDebit == manualRounds && magazineDebit == manualRounds && projectiles.Count > 0;
                    if (result) passed++;
                    Record("native_cannon_range_bank", $"{(result ? "PASS_NATIVE_20KM_MANUAL_AND_HUD" : "FAIL")};" +
                        $"bank={station.WeaponInfo.name};distance_m={distance:F0};hud_inside_clear={hudInside};hud_outside_rejected={hudOutside};" +
                        $"native_lock={locked};auto_allowed={autoAllowed};native_auto_acquired={initiallyAcquired};auto_trigger_calls={autoTriggers};auto_aligned={alignedSince >= 0f};" +
                        $"live_selected_bank={Selected()};manual_trigger_calls={manualTriggers};manual_rounds={manualRounds};" +
                        $"gun_reserve_debit={reserveDebit};gun_magazine_debit={magazineDebit};native_projectiles={projectiles.Count};" +
                        $"new_native_muzzle_rounds={freshMuzzleRounds};without_proximity_fuse_target={ordinaryRounds}");
                    FortressGunCollision.ReviewObserver = observe;
                    FortressAutomaticBattery.ReviewTrigger = trigger;
                    manager.ClearTargetList();
                    foreach (var turret in turrets)
                    {
                        turret.SetTarget(PersistentID.None, station.Number);
                        turret.SetManual(false);
                    }
                    Despawn(inside);
                    inside = null;
                    yield return new WaitForFixedUpdate();
                }
            }
            finally
            {
                FortressGunCollision.ReviewObserver = observe;
                FortressAutomaticBattery.ReviewTrigger = trigger;
                Despawn(inside);
                Despawn(outside);
                Destroy(hudRoot);
                flightHud.waterline.enabled = previousWaterline;
                flightHud.velocityVector.transform.localScale = previousVectorScale;
                flightHud.velocityVector.color = previousVectorColor;
                if (Valid())
                {
                    foreach (var bank in batteries)
                    foreach (var turret in bank.Turrets)
                    {
                        if (turret == null) continue;
                        turret.SetTarget(PersistentID.None, bank.Number);
                        turret.SetManual(false);
                    }
                    manager.ClearTargetList();
                    if (original != null) manager.SetActiveStation(original.Number);
                    foreach (var target in Enumerable.Reverse(originalTargets))
                        if (target != null && !target.disabled) manager.AddTargetList(target);
                }
                bool complete = Valid() && passed == batteries.Length;
                Record("native_cannon_ranges", $"{(complete ? "PASS_FOUR_NATIVE_SHARED_25KM_AND_HUD" : "FAIL")};" +
                    $"banks={passed};rebound_after_loadout={rebound};manual_limit_m={manual:F0};automatic_limit_m={automatic:F0};test_distance_m={inRange:F0}");
                completed(complete);
            }
        }
    }
}
