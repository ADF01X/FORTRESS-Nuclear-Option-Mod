using System;
using System.Collections;
using System.Diagnostics;
using System.Linq;
using HarmonyLib;
using UnityEngine;

namespace DFB.Fortress
{
    public sealed partial class RunwayProbe
    {
        private static readonly System.Reflection.FieldInfo ReviewMuzzles = AccessTools.Field(typeof(Gun), "muzzles");
        private static readonly System.Reflection.FieldInfo LastGunShot = AccessTools.Field(typeof(Gun), "lastFired");
        private static readonly System.Reflection.FieldInfo ManualAim = AccessTools.Field(typeof(Turret), "manualVector");
        private static readonly System.Reflection.FieldInfo ManualMode = AccessTools.Field(typeof(Turret), "manual");
        private static readonly System.Reflection.FieldInfo AcquisitionMode = AccessTools.Field(typeof(Turret), "targetAcquisitionMode");
        private static readonly System.Reflection.FieldInfo DefensiveOnly = AccessTools.Field(typeof(Turret), "onlyDefensive");
        private static readonly System.Reflection.FieldInfo LastAssessment = AccessTools.Field(typeof(Turret), "lastTargetAssessment");

        private sealed class ObstructedGunAim
        {
            internal WeaponStation Station;
            internal Gun Gun;
            internal Turret Turret;
            internal FortressGunGuard Guard;
            internal Transform Reference;
            internal Vector3 LocalDirection;
        }

        private static ObstructedGunAim FindObstructedAim(WeaponStation station, FortressFireSafety safety, bool upper)
        {
            if (ReviewMuzzles == null) return null;
            var azimuths = new[] { 90f, -90f, 60f, -60f, 120f, -120f, 30f, -30f, 150f, -150f, 0f, 180f };
            foreach (var turret in station.Turrets)
            {
                if (turret.name.StartsWith("Ventral_", StringComparison.Ordinal) == upper) continue;
                var yaw = turret.transform;
                var reference = yaw.parent;
                if (reference == null) continue;
                // Group membership is native; select the weapon beneath this angular pivot.
                var gun = station.Weapons.OfType<Gun>().FirstOrDefault(weapon => weapon.transform.IsChildOf(yaw));
                var guard = gun != null ? gun.GetComponent<FortressGunGuard>() : null;
                if (guard == null || !(ReviewMuzzles.GetValue(gun) is Transform[] muzzles) ||
                    muzzles.Length != 2 || muzzles.Any(muzzle => muzzle == null || muzzle.parent == null))
                    continue;
                var pitch = muzzles[0].parent;
                if (pitch.parent != yaw || muzzles[1].parent != pitch) continue;

                // Stay inside the real 95-degree hemisphere and elevation limits.
                var elevation = Quaternion.Euler(upper ? 4.45f : -4.45f, 0f, 0f);
                foreach (float azimuth in azimuths)
                {
                    var turn = Quaternion.Euler(0f, azimuth, 0f);
                    var pose = reference.localToWorldMatrix *
                        Matrix4x4.TRS(yaw.localPosition, turn, yaw.localScale) *
                        Matrix4x4.TRS(pitch.localPosition, elevation, pitch.localScale);
                    if (!muzzles.All(muzzle => !safety.ClearBore(pose.MultiplyPoint3x4(muzzle.localPosition),
                        pose.MultiplyVector(muzzle.localRotation * Vector3.forward).normalized, yaw))) continue;
                    return new ObstructedGunAim
                    {
                        Station = station,
                        Gun = gun,
                        Turret = turret,
                        Guard = guard,
                        Reference = reference,
                        LocalDirection = turn * elevation * Vector3.forward
                    };
                }
            }
            return null;
        }

        private IEnumerator VerifyBlockedBore(Aircraft fixture, WeaponStation[] stations, FortressFireSafety safety,
            Action<bool> completed)
        {
            var aim = FindObstructedAim(stations[2], safety, true);
            if (aim == null)
            {
                yield return null;
                if (IsUnownedReviewAircraft(fixture) && !fixture.disabled)
                    aim = FindObstructedAim(stations[2], safety, false);
            }
            if (aim == null || LastGunShot == null || ManualAim == null || ManualMode == null)
            {
                Record("native_obstructed_bore", "FAIL: no reachable native aim found for the visual obstruction trial");
                completed(false);
                yield break;
            }

            bool SameFixture() => IsUnownedReviewAircraft(fixture) && !fixture.disabled && fixture.rb != null &&
                aim.Gun != null && aim.Turret != null && aim.Reference != null;
            var originalAim = (Vector3)ManualAim.GetValue(aim.Turret);
            var originalMode = (bool)ManualMode.GetValue(aim.Turret);
            int testedFrames = 0, initialAmmo = -1, finalAmmo = -1;
            float initialLastShot = -1f, finalLastShot = -2f;
            bool aimed = false;
            try
            {
                aim.Turret.SetManual(true);
                float aimDeadline = Time.realtimeSinceStartup + 3.5f;
                while (SameFixture() && Time.realtimeSinceStartup < aimDeadline)
                {
                    aim.Turret.SetVector(aim.Reference.TransformDirection(aim.LocalDirection));
                    yield return null;
                    if (!SameFixture()) break;
                    if (aim.Gun.Safety || aim.Gun.GetAmmoLoaded() <= 0 || aim.Guard.Clear()) continue;
                    aimed = true;
                    break;
                }
                if (aimed)
                {
                    initialAmmo = aim.Gun.ammo;
                    initialLastShot = (float)LastGunShot.GetValue(aim.Gun);
                    float next = Time.realtimeSinceStartup + .55f;
                    while (SameFixture() && Time.realtimeSinceStartup < next)
                    {
                        aim.Turret.SetVector(aim.Reference.TransformDirection(aim.LocalDirection));
                        if (!aim.Gun.Safety && aim.Gun.GetAmmoLoaded() > 0 && !aim.Guard.Clear())
                        {
                            aim.Gun.Fire(fixture, null, fixture.rb.velocity, aim.Station, default);
                            testedFrames++;
                        }
                        yield return null;
                    }
                    if (SameFixture())
                    {
                        finalAmmo = aim.Gun.ammo;
                        finalLastShot = (float)LastGunShot.GetValue(aim.Gun);
                    }
                }
            }
            finally
            {
                if (SameFixture())
                {
                    aim.Turret.SetVector(originalAim);
                    aim.Turret.SetManual(originalMode);
                }
            }
            bool noShot = initialLastShot == finalLastShot;
            bool passed = aimed && SameFixture() && testedFrames >= 5 && initialAmmo == finalAmmo && noShot;
            Record("native_obstructed_bore", $"{(passed ? "PASS_NATIVE_BLOCK_WITHOUT_AMMO_DEBIT" : "FAIL")};" +
                $"turret={aim.Turret?.name};aim_safety_was_clear={aimed};trigger_frames={testedFrames};" +
                $"ammo={initialAmmo}->{finalAmmo};native_last_shot_unchanged={noShot}");
            completed(passed);
        }

        private IEnumerator VerifyNativeFire(Action<bool> completed)
        {
            var fixture = aircraft;
            var safety = fixture != null ? fixture.GetComponent<FortressFireSafety>() : null;
            var stations = new[] {
                fixture?.weaponStations.FirstOrDefault(s => s.WeaponInfo?.name == NativeBattery.UpperInfoKey),
                fixture?.weaponStations.FirstOrDefault(s => s.WeaponInfo?.name == NativeBattery.LowerInfoKey),
                fixture?.weaponStations.FirstOrDefault(s => s.WeaponInfo?.name == NativeBattery.NoseInfoKey) };
            var aft = fixture?.weaponStations.FirstOrDefault(s => s.WeaponInfo?.name == NativeBattery.RearInfoKey);
            var batteries = stations.Concat(new[] { aft }).ToArray();
            bool separate = batteries.All(s => s != null && s.Weapons.Count == 4 && s.Turrets.Count == 4) &&
                batteries.Select(s => s.Number).Distinct().Count() == 4 &&
                fixture.weaponManager.hardpointSets.Length == PayloadRegistry.LoadoutSetCount;
            if (!IsUnownedReviewAircraft(fixture) || safety == null || !separate || !safety.GeometryReady)
            {
                Record("native_fire", "FAIL: isolated airborne aircraft, battery or prepared visual query unavailable");
                Record("native_self_hit", "FAIL: no valid fixture for firing and damage snapshot");
                completed(false);
                yield break;
            }

            var partHealth = Resources.FindObjectsOfTypeAll<UnitPart>()
                .Where(part => part != null && part.gameObject.activeInHierarchy && part.parentUnit == fixture)
                .Select(part => (Part: part, HitPoints: part.hitPoints, Attached: !part.IsDetached())).ToArray();
            if (partHealth.Length == 0 || partHealth.Count(state => state.Part.name == "engine_L" || state.Part.name == "engine_R") != 2)
            {
                Record("native_self_hit", $"FAIL: missing live native part coverage;parts={partHealth.Length}");
                completed(false);
                yield break;
            }

            var clock = new Stopwatch();
            double maxCallMilliseconds = 0;
            int totalFrames = 0, totalRounds = 0, passedGroups = 0;
            var names = new[] { "upper", "lower", "nose" };
            int roundsEach = NativeBattery.RoundsPerTurret;
            bool reserve = batteries.All(bank => bank.FullAmmo == roundsEach * 4 &&
                bank.Weapons.All(gun => gun.GetFullAmmo() == roundsEach && gun.GetAmmoTotal() == roundsEach)) &&
                stations[2].Turrets.Count(t => t.name.StartsWith("Ventral_", StringComparison.Ordinal)) == 2 &&
                batteries.All(bank => Mathf.Abs(bank.WeaponInfo.massPerRound - stations[0].WeaponInfo.massPerRound) < .0001f &&
                    Mathf.Abs(bank.WeaponInfo.costPerRound - stations[0].WeaponInfo.costPerRound) < .000001f);
            Record("nose_battery", $"{(reserve ? "PASS_FOUR_NATIVE_TURRETS" : "FAIL")};turrets=4;" +
                $"nose_rounds={stations[2].FullAmmo};nose_rounds_each={stations[2].FullAmmo / 4};" +
                $"aft_rounds_each={aft.FullAmmo / 4};slots={fixture.weaponManager.hardpointSets.Length}");
            Record("battery_reserve", $"{(reserve ? "PASS_16_EQUAL_RESERVES" : "FAIL")};banks=4;rounds_each={roundsEach};" +
                $"full_ammo={batteries.Sum(bank => bank.FullAmmo)};mass_kg={batteries.Sum(bank => bank.FullAmmo * bank.WeaponInfo.massPerRound):F2};" +
                $"price={batteries.Sum(bank => bank.FullAmmo * bank.WeaponInfo.costPerRound):F6}");
            var ammoMount = fixture.weaponManager.hardpointSets[PayloadRegistry.CannonSetIndex].mount.WeaponMount;
            bool free = batteries.All(bank => bank.WeaponInfo.costPerRound == 0f) &&
                ammoMount != null && ammoMount.GunAmmo && ammoMount.emptyCost == 0f && ammoMount.info.costPerRound == 0f;
            Record("native_cannon_price", $"{(free ? "PASS_FOUR_FREE_NATIVE_BANKS" : "FAIL")};" +
                $"rounds={batteries.Sum(bank => bank.FullAmmo)};mount_price_m={ammoMount?.emptyCost:F6};" +
                $"per_round_m={string.Join(",", batteries.Select(bank => bank.WeaponInfo.costPerRound))}");
            for (int group = 0; group < stations.Length; group++)
            {
                var station = stations[group];
                var other = batteries.Where(candidate => candidate != station)
                    .Select(candidate => (Station: candidate, Ammo: candidate.Ammo)).ToArray();
                int initialAmmo = station.Ammo, samples = 0;
                var barrels = station.Weapons.OfType<Gun>().Select(gun => (Gun: gun, Ammo: gun.ammo)).ToArray();
                void AimAtOpenSky()
                {
                    foreach (var turret in station.Turrets)
                    {
                        float elevation = turret.name.StartsWith("Ventral_", StringComparison.Ordinal) ? -1.6f : 1.6f;
                        turret.SetVector((fixture.transform.forward + fixture.transform.up * elevation).normalized);
                    }
                }
                try
                {
                    AimAtOpenSky();
                    foreach (var turret in station.Turrets) turret.SetManual(true);
                    float settleBy = Time.realtimeSinceStartup + .65f;
                    while (IsUnownedReviewAircraft(fixture) && Time.realtimeSinceStartup < settleBy) yield return null;
                    float until = Time.realtimeSinceStartup + 1.1f;
                    while (IsUnownedReviewAircraft(fixture) && !fixture.disabled && Time.realtimeSinceStartup < until)
                    {
                        AimAtOpenSky();
                        clock.Restart();
                        station.Fire(fixture, null);
                        clock.Stop();
                        maxCallMilliseconds = Math.Max(maxCallMilliseconds, clock.Elapsed.TotalMilliseconds);
                        samples++;
                        yield return null;
                    }
                    bool valid = IsUnownedReviewAircraft(fixture) && !fixture.disabled;
                    int fired = valid ? initialAmmo - station.Ammo : 0;
                    bool independent = valid && other.All(groupAmmo => groupAmmo.Station.Ammo == groupAmmo.Ammo);
                    int gunsFired = barrels.Count(barrel => barrel.Gun.ammo < barrel.Ammo);
                    if (independent && samples >= 5 && fired > 0 && gunsFired == 4) passedGroups++;
                    totalFrames += samples; totalRounds += fired;
                    Record("surface_battery_fire", $"group={names[group]};guns=4;guns_fired={gunsFired};rounds={fired};other_groups_unchanged={independent}");
                }
                finally
                {
                    foreach (var turret in station.Turrets) if (turret != null) turret.SetManual(false);
                }
                // Let the native gun finish its last fixed-tick burst before checking the other group.
                yield return new WaitForSeconds(.15f);
            }
            bool passed = reserve && passedGroups == 3 && maxCallMilliseconds < 100;
            Record("main_surface_controls", $"{(passed ? "PASS_NATIVE_UPPER_LOWER_SPLIT" : "FAIL")};upper=4;lower=4;nose=4;independent_firing_groups={passedGroups}");
            Record("native_fire", $"{(passed ? "PASS_NATIVE_TRIGGER_AND_PROJECTILES" : "FAIL")};" +
                $"trigger_frames={totalFrames};rounds_expended={totalRounds};max_trigger_call_ms={maxCallMilliseconds:F2}");
            bool guardBlocked = false;
            if (passed) yield return VerifyBlockedBore(fixture, stations, safety, blocked => guardBlocked = blocked);
            var changed = partHealth.Where(state =>
                state.Part == null || !float.IsFinite(state.Part.hitPoints) ||
                Mathf.Abs(state.Part.hitPoints - state.HitPoints) > .0001f ||
                state.Attached != !state.Part.IsDetached()).ToArray();
            bool protectedAircraft = passed && guardBlocked && IsUnownedReviewAircraft(fixture) && !fixture.disabled && changed.Length == 0;
            string differences = string.Join(",", changed.Select(state => state.Part == null
                ? "removed" : $"{state.Part.name}:{state.HitPoints:F4}->{state.Part.hitPoints:F4}"));
            Record("native_self_hit", $"{(protectedAircraft ? "PASS_OUTWARD_FIRE_WITHOUT_OWN_DAMAGE" : "FAIL")};" +
                $"parts={partHealth.Length};own_hp_changes={changed.Length};outward_rounds={totalRounds};" +
                $"obstruction_blocked={guardBlocked};changes={differences}");
            bool automatic = false;
            if (protectedAircraft) yield return VerifyAutomaticBattery(fixture, batteries, valid => automatic = valid);
            bool actualContacts = false;
            if (automatic) yield return VerifyNativeAutomaticContactFire(fixture, stations, valid => actualContacts = valid);
            bool heavyHangar = false, travel = false, missileProximity = false;
            clusterEmissionVerified = false;
            if (protectedAircraft && IsUnownedReviewAircraft(fixture) && !fixture.disabled)
                yield return VerifyNativeMissileDefence(fixture, valid => missileProximity = valid);
            if (protectedAircraft && IsUnownedReviewAircraft(fixture) && !fixture.disabled)
                yield return VerifyHeavyHangarFire(fixture, stations[1], valid => heavyHangar = valid);
            if (protectedAircraft && IsUnownedReviewAircraft(fixture) && !fixture.disabled)
                yield return VerifyProjectileTravel(fixture, stations[0], valid => travel = valid);
            bool wingLaunches = false;
            if (protectedAircraft && IsUnownedReviewAircraft(fixture) && !fixture.disabled)
                yield return VerifyWingMissileLaunches(fixture, valid => wingLaunches = valid);
            bool cannonRanges = false;
            if (protectedAircraft && IsUnownedReviewAircraft(fixture) && !fixture.disabled)
                yield return VerifyNativeCannonRanges(fixture, batteries, valid => cannonRanges = valid);
            completed(free && protectedAircraft && automatic && actualContacts && missileProximity && heavyHangar && travel && wingLaunches &&
                cannonRanges && clusterEmissionVerified);
        }

        private IEnumerator VerifyAutomaticBattery(Aircraft fixture, WeaponStation[] batteries, Action<bool> completed)
        {
            var turrets = batteries.SelectMany(s => s.Turrets).ToArray();
            foreach (var station in batteries) station.SetStationActive(fixture, false);
            var modelRoles = ((Unit)fixture).definition.roleIdentity;
            bool allCategories = batteries.All(station =>
            {
                var roles = station.WeaponInfo.effectiveness;
                return roles.antiAir * modelRoles.antiAir > 0f && roles.antiMissile * modelRoles.antiMissile > 0f &&
                    roles.antiSurface * modelRoles.antiSurface > 0f && station.WeaponInfo.targetRequirements.lineOfSight;
            });
            bool configured = AcquisitionMode != null && DefensiveOnly != null && LastAssessment != null &&
                ManualMode != null && turrets.All(turret => Convert.ToInt32(AcquisitionMode.GetValue(turret)) == 3 &&
                    !(bool)DefensiveOnly.GetValue(turret) && !(bool)ManualMode.GetValue(turret));
            float start = Time.timeSinceLevelLoad, deadline = Time.realtimeSinceStartup + 2.2f;
            int assessed = 0;
            while (configured && IsUnownedReviewAircraft(fixture) && !fixture.disabled && Time.realtimeSinceStartup < deadline)
            {
                assessed = turrets.Count(turret => (float)LastAssessment.GetValue(turret) > start);
                if (assessed == turrets.Length) break;
                yield return null;
            }
            bool passed = IsUnownedReviewAircraft(fixture) && !fixture.disabled && configured && allCategories && assessed == 16;
            Record("automatic_battery", $"{(passed ? "PASS_NATIVE_DATALINK_AFTER_DESELECT" : "FAIL")};" +
                $"turrets={turrets.Length};assessed={assessed};air_missile_surface={allCategories};" +
                $"actual_targets={turrets.Count(turret => turret.GetTarget() != null)}");
            completed(passed);
        }
    }
}
