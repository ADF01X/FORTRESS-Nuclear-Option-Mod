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
        private static readonly System.Reflection.MethodInfo NativeSensorSearch =
            AccessTools.Method(typeof(TargetDetector), "TargetSearch");
        private static readonly System.Reflection.FieldInfo TimeOnTarget = AccessTools.Field(typeof(Turret), "timeOnTarget");
        private static readonly System.Reflection.FieldInfo LockTime = AccessTools.Field(typeof(Turret), "lockTime");
        private static readonly System.Reflection.FieldInfo ReviewPilotState = AccessTools.Field(typeof(Pilot), "currentState");

        private sealed class NativeAimReview
        {
            internal int OnTarget, ClearBore, Calls;
            internal float LongestLock;

            internal void Sample(WeaponStation station, Unit target)
            {
                foreach (var turret in station.Turrets.Where(turret => turret != null && turret.GetTarget() == target))
                {
                    var gun = turret.GetWeapon() as Gun;
                    if (gun == null) continue;
                    float lockSeconds = TimeOnTarget == null ? 0f : (float)TimeOnTarget.GetValue(turret);
                    LongestLock = Mathf.Max(lockSeconds, LongestLock);
                    if (!gun.Safety && LockTime != null && lockSeconds > (float)LockTime.GetValue(turret)) OnTarget++;
                    var guard = gun.GetComponent<FortressGunGuard>();
                    if (guard != null && guard.Clear()) ClearBore++;
                }
            }

            public override string ToString() => $"on_target_samples={OnTarget};clear_bore_samples={ClearBore};" +
                $"longest_lock_s={LongestLock:F3};native_trigger_calls={Calls}";
        }

        private sealed class BatteryContactResult
        {
            internal bool Seen, HeldWhileManual, ReturnedToAuto, Removed;
            internal bool PassiveAircraft;
            internal int Shots, FiringTurrets, Sensors, ProximityBursts;
            internal float Nearest = float.PositiveInfinity;
            internal float PlannedDistance, ProjectedSightSweep;
            internal float InitialAirSpeedDelta;
            internal int GroundAttempt;
            internal string Name, Failure;
            internal readonly NativeAimReview Aim = new NativeAimReview();
        }

        private static bool AnyTurretCanAim(WeaponStation station, Vector3 position) => station.Turrets.Any(turret =>
            turret != null && turret.GetWeapon() is Gun gun &&
            gun.GetComponent<FortressGunGuard>() is FortressGunGuard guard && guard.CanAimWithoutObstruction(position));

        private static AircraftDefinition ReviewAircraftDefinition()
        {
            var allowed = new[] { "trainer", "COIN", "VTOLTrainer1" };
            return allowed.Select(key => Encyclopedia.i.aircraft.FirstOrDefault(definition => definition.jsonKey == key &&
                definition.unitPrefab != null && definition.IsAllowed(MissionManager.AllowEventContent) &&
                definition.unitPrefab.GetComponentInChildren<Gun>(true) == null)).FirstOrDefault(definition => definition != null);
        }

        private static VehicleDefinition ReviewSurfaceDefinition(WeaponStation station)
        {
            var keys = new[] { "Truck2-L", "HLT-L", "UGVDozer1" };
            return keys.Select(key => Encyclopedia.i.vehicles.FirstOrDefault(definition => definition.jsonKey == key &&
                definition.unitPrefab != null && definition.IsAllowed(MissionManager.AllowEventContent) &&
                definition.typeIdentity.surface > 0f && definition.armorTier <= station.WeaponInfo.armorTierEffectiveness &&
                definition.unitPrefab.GetComponentInChildren<Weapon>(true) == null &&
                definition.unitPrefab.GetComponentInChildren<Turret>(true) == null))
                .FirstOrDefault(definition => definition != null);
        }

        private static Unit SpawnReviewContact(Aircraft fixture, FactionHQ hostile, WeaponStation station, bool air,
            BatteryContactResult result, float airDistance = 685f, int groundAttempt = 0, int steadyAirAttempt = 0)
        {
            var direction = Vector3.ProjectOnPlane(fixture.transform.forward, Vector3.up).normalized;
            var position = fixture.transform.position;
            var rotation = Quaternion.LookRotation(direction, Vector3.up);
            var identity = "DFB offline battery " + (air ? "air " : "ground ") + Guid.NewGuid().ToString("N");
            if (air)
            {
                var definition = ReviewAircraftDefinition();
                if (definition == null)
                {
                    result.Failure = "no allowed unarmed stock trainer";
                    return null;
                }
                int sets = definition.unitPrefab.GetComponent<Aircraft>().weaponManager.hardpointSets.Length;
                var empty = FortressLoadouts.Empty(sets);
                bool steady = steadyAirAttempt > 0;
                var initialVelocity = steady ? fixture.rb.velocity : direction * Mathf.Clamp(fixture.speed + 3f, 66f, 113f);
                if (steady)
                {
                    var horizontal = Vector3.ProjectOnPlane(initialVelocity, Vector3.up);
                    if (horizontal.sqrMagnitude < 400f || !float.IsFinite(initialVelocity.sqrMagnitude))
                    {
                        result.Failure = "fixture has no steady forward velocity to match";
                        return null;
                    }
                    direction = horizontal.normalized;
                    rotation = Quaternion.LookRotation(initialVelocity.normalized, Vector3.up);
                }
                var airRight = Vector3.Cross(Vector3.up, direction);
                var center = position + direction * airDistance;
                bool found = false;
                float airSideSign = steadyAirAttempt == 2 ? -1f : 1f;
                foreach (float altitude in new[] { Mathf.Max(210f, airDistance * .12f), Mathf.Max(315f, airDistance * .23f) })
                {
                    foreach (float side in new[] { -85f, 85f, 175f, -175f, 0f })
                    {
                        var candidate = center + Vector3.up * altitude + airRight * (side * airSideSign);
                        if (!AnyTurretCanAim(station, candidate) || steady &&
                            (BombTestTerrainClearance(candidate) < 160f ||
                             Physics.Linecast(position, candidate, PhysicsLayers.StaticsMask, QueryTriggerInteraction.Ignore))) continue;
                        result.PlannedDistance = Vector3.Distance(position, candidate);
                        position = candidate;
                        found = true;
                        break;
                    }
                    if (found) break;
                }
                if (!found)
                {
                    result.Failure = "no line of fire through the modeled gun openings";
                    return null;
                }
                return Spawner.i.SpawnAircraft(null, definition.unitPrefab, empty, .35f, default, position.ToGlobalPosition(),
                    rotation, initialVelocity, null, hostile, identity, .15f, .75f);
            }
            var vehicle = ReviewSurfaceDefinition(station);
            if (vehicle == null)
            {
                result.Failure = $"no allowed unarmed stock truck under armor rating {station.WeaponInfo.armorTierEffectiveness:F1}";
                return null;
            }
            result.Name = vehicle.jsonKey;
            result.GroundAttempt = groundAttempt;
            // A close truck can sweep through the ventral firing arc before the
            // stock lock interval finishes. Prefer a longer, low-angular-rate pass.
            var groundTrack = Vector3.ProjectOnPlane(fixture.rb.velocity, Vector3.up);
            var aheadDirection = groundTrack.sqrMagnitude > 25f ? groundTrack.normalized : direction;
            var right = Vector3.Cross(Vector3.up, aheadDirection);
            var sightOrigin = position + Vector3.up * 2f;
            var projectedSightOrigin = sightOrigin + Vector3.ClampMagnitude(fixture.rb.velocity * 1.5f, 240f);
            var forwardDistances = groundAttempt == 1
                ? new[] { 1750f, 2200f, 1450f, 1150f, 890f, 695f }
                : new[] { 2350f, 2700f, 1950f, 1575f, 1150f, 870f, 665f };
            float sideSign = groundAttempt == 1 ? 1f : -1f;
            int casts = 0, staticLand = 0, clearGround = 0, visible = 0, lowSweep = 0;
            foreach (float ahead in forwardDistances)
            {
                foreach (float side in new[] { 65f, -65f, 115f, -115f, 0f, 175f, -175f, 235f, -235f, 310f, -310f })
                {
                    ++casts;
                    Vector3 overhead = position + aheadDirection * ahead + right * (side * sideSign) + Vector3.up * 240f;
                    if (!Physics.Raycast(overhead, Vector3.down, out var surface, Mathf.Max(620f, fixture.radarAlt + 850f),
                            PhysicsLayers.StaticsMask, QueryTriggerInteraction.Ignore) ||
                        !(surface.collider is TerrainCollider || surface.collider is MeshCollider) ||
                        surface.collider.GetComponentInParent<Unit>() != null || surface.collider.attachedRigidbody != null ||
                        surface.normal.y < .84f || surface.point.ToGlobalPosition().y < 1f ||
                        position.y - surface.point.y < 38f) continue;
                    ++staticLand;
                    var above = surface.point + Vector3.up * 3.2f;
                    if (Physics.OverlapCapsule(surface.point + Vector3.up * .8f, above, 3.1f, ~0,
                            QueryTriggerInteraction.Ignore).Any(collider => collider != surface.collider &&
                            !(collider is TerrainCollider) && collider.bounds.max.y > surface.point.y + .5f)) continue;
                    ++clearGround;
                    var sight = above - sightOrigin;
                    float range = sight.magnitude;
                    if (range >= NativeBattery.AutomaticRangeMeters ||
                        Physics.Linecast(sightOrigin, above, PhysicsLayers.StaticsMask, QueryTriggerInteraction.Ignore) ||
                        Physics.Linecast(projectedSightOrigin, above, PhysicsLayers.StaticsMask, QueryTriggerInteraction.Ignore) ||
                        !AnyTurretCanAim(station, above)) continue;
                    ++visible;
                    float angularSweep = Vector3.Angle(sight, above - projectedSightOrigin);
                    if (angularSweep > 6.5f) continue;
                    ++lowSweep;
                    Vector3 target = surface.point + Vector3.up * Mathf.Max(.18f, vehicle.spawnOffset.y);
                    result.PlannedDistance = range;
                    result.ProjectedSightSweep = angularSweep;
                    return Spawner.i.SpawnVehicle(vehicle.unitPrefab, target.ToGlobalPosition(), rotation, Vector3.zero,
                        hostile, identity, .22f, holdPosition: true, player: null);
                }
            }
            result.Failure = $"no safe visible stock ground slot;casts={casts};land={staticLand};" +
                $"clear={clearGround};visible={visible};low_sweep={lowSweep};aircraft_radar_alt_m={fixture.radarAlt:F1}";
            return null;
        }

        private IEnumerator ReviewAutomaticContact(Aircraft fixture, FactionHQ hostile, WeaponStation station,
            WeaponStation fallback, bool air, BatteryContactResult result, float airDistance = 685f, bool requireAirburst = true,
            int groundAttempt = 0, int steadyAirAttempt = 0)
        {
            var guns = station.Turrets.Select(t => (Turret: t, Gun: t.GetWeapon() as Gun))
                .Where(pair => pair.Gun != null).ToArray();
            var original = fixture.weaponManager.currentWeaponStation;
            var previousObserver = FortressGunCollision.ReviewObserver;
            var previousTrigger = FortressAutomaticBattery.ReviewTrigger;
            Unit target = null;
            bool ValidFixture() => IsUnownedReviewAircraft(fixture) && !fixture.disabled && fixture.rb != null;
            try
            {
                if (air)
                {
                    fixture.weaponManager.SetActiveStation(station.Number);
                    // This aircraft is deliberately unowned. Use the same native change that player selection invokes.
                    foreach (var pair in guns) pair.Turret.SetManual(true);
                }
                try { target = SpawnReviewContact(fixture, hostile, station, air, result, airDistance, groundAttempt, steadyAirAttempt); }
                catch (Exception exception) { result.Failure = "stock spawn: " + exception.Message; }
                if (target == null || target.NetworkHQ != hostile || target.NetworkHQ == fixture.NetworkHQ)
                {
                    result.Failure ??= "no stock hostile contact or safe test location";
                    yield break;
                }
                if (steadyAirAttempt > 0)
                {
                    if (!(target is Aircraft passive) || !passive.IsServer || !passive.LocalSim || passive.Player != null ||
                        passive.rb == null || ReviewPilotState == null)
                    {
                        result.Failure = "stock target is not an unowned, locally simulated aircraft";
                        yield break;
                    }
                    if (passive.autopilot != null) passive.autopilot.enabled = false;
                    foreach (var pilot in passive.pilots) if (pilot != null) pilot.SwitchState(null);
                    result.PassiveAircraft = passive.pilots.Any(pilot => pilot != null) &&
                        passive.pilots.All(pilot => pilot == null || ReviewPilotState.GetValue(pilot) == null) &&
                        (passive.autopilot == null || !passive.autopilot.enabled);
                    result.InitialAirSpeedDelta = (passive.rb.velocity - fixture.rb.velocity).magnitude;
                    if (!result.PassiveAircraft || !float.IsFinite(result.InitialAirSpeedDelta) || result.InitialAirSpeedDelta > 8f)
                    {
                        result.Failure = "stock target did not retain the matched launch velocity or passive controls";
                        yield break;
                    }
                }
                result.Name = target.definition.jsonKey;
                FortressAutomaticBattery.ReviewTrigger = (gun, contact) =>
                {
                    if (gun.attachedUnit == fixture && gun.info == station.WeaponInfo && contact == target) result.Aim.Calls++;
                };
                var detectors = fixture.GetComponentsInChildren<TargetDetector>(true).Where(detector => detector.activated &&
                    detector.IsOperational() && detector.GetAttachedUnit() == fixture && detector.GetScanPoint() != null).ToArray();
                result.Sensors = detectors.Length;
                // Scan with the stock detector. Its own distance, geometry and faction checks produce the contact.
                foreach (var detector in detectors) NativeSensorSearch?.Invoke(detector, null);
                if (air)
                {
                    var shots = guns.Select(pair => (float)LastGunShot.GetValue(pair.Gun)).ToArray();
                    float holdUntil = Time.realtimeSinceStartup + .42f;
                    while (ValidFixture() && target != null && Time.realtimeSinceStartup < holdUntil)
                    {
                        result.Seen |= fixture.NetworkHQ.GetTrackingData(target.persistentID) != null;
                        yield return null;
                    }
                    result.HeldWhileManual = ValidFixture() && fixture.weaponManager.currentWeaponStation == station &&
                        guns.Select((pair, i) => (bool)ManualMode.GetValue(pair.Turret) &&
                            (float)LastGunShot.GetValue(pair.Gun) == shots[i]).All(value => value);
                    if (!ValidFixture() || target == null || target.disabled) yield break;
                    fixture.weaponManager.SetActiveStation(fallback.Number);
                    result.ReturnedToAuto = guns.All(pair => !(bool)ManualMode.GetValue(pair.Turret)) &&
                        fixture.weaponManager.currentWeaponStation != station;
                    FortressGunCollision.ReviewObserver = sample =>
                    {
                        if (sample.Owner == fixture && sample.Info == station.WeaponInfo && sample.ProximityBurst && sample.Round.target == target)
                            result.ProximityBursts++;
                    };
                }
                var ammo = guns.Select(pair => pair.Gun.ammo).ToArray();
                var lastShots = guns.Select(pair => (float)LastGunShot.GetValue(pair.Gun)).ToArray();
                var acquired = new bool[guns.Length];
                var fired = new bool[guns.Length];
                float until = Time.realtimeSinceStartup + (air ? 5.0f : 7.0f);
                float nextAimSample = 0f;
                float nextFixtureScan = Time.time + .35f;
                while (ValidFixture() && target != null && Time.realtimeSinceStartup < until)
                {
                    if ((!air || steadyAirAttempt > 0) && Time.time >= nextFixtureScan)
                    {
                        foreach (var detector in detectors)
                            if (detector != null && detector.IsOperational()) NativeSensorSearch?.Invoke(detector, null);
                        nextFixtureScan = Time.time + .35f;
                    }
                    result.Seen |= fixture.NetworkHQ.GetTrackingData(target.persistentID) != null;
                    result.Nearest = Mathf.Min(result.Nearest, Vector3.Distance(fixture.transform.position, target.transform.position));
                    for (int i = 0; i < guns.Length; ++i)
                    {
                        var pair = guns[i];
                        acquired[i] |= pair.Turret.GetTarget() == target && !(bool)ManualMode.GetValue(pair.Turret);
                        fired[i] |= acquired[i] && pair.Gun.ammo < ammo[i] && (float)LastGunShot.GetValue(pair.Gun) > lastShots[i];
                    }
                    result.Shots = guns.Select((pair, i) => fired[i] ? Mathf.Max(0, ammo[i] - pair.Gun.ammo) : 0).Sum();
                    result.FiringTurrets = fired.Count(value => value);
                    if (Time.realtimeSinceStartup >= nextAimSample)
                    {
                        result.Aim.Sample(station, target);
                        nextAimSample = Time.realtimeSinceStartup + .12f;
                    }
                    if ((result.FiringTurrets > 0 && (!air || !requireAirburst || result.ProximityBursts > 0)) || target.disabled) break;
                    yield return null;
                }
                if (result.FiringTurrets == 0)
                    result.Failure = $"native aimed contact did not fire; acquired={acquired.Count(value => value)}";
            }
            finally
            {
                FortressGunCollision.ReviewObserver = previousObserver;
                FortressAutomaticBattery.ReviewTrigger = previousTrigger;
                if (target != null)
                {
                    try
                    {
                        if (target.Identity != null && target.NetworkHQ == hostile)
                            NetworkManagerNuclearOption.i.ServerObjectManager.Destroy(target.Identity);
                        else result.Failure = "spawned target identity unavailable for cleanup";
                    }
                    catch (Exception exception) { result.Failure = "stock despawn: " + exception.Message; }
                }
                if (ValidFixture())
                {
                    foreach (var pair in guns) if (pair.Turret != null) pair.Turret.SetManual(false);
                    if (original != null) fixture.weaponManager.SetActiveStation(original.Number);
                }
                result.Removed = target == null || !target.gameObject.activeInHierarchy || !target.IsServer;
            }
            yield return null;
            result.Removed |= target == null || !target.gameObject.activeInHierarchy || !target.IsServer;
        }

        private IEnumerator VerifyNativeAutomaticContactFire(Aircraft fixture, WeaponStation[] main, Action<bool> completed)
        {
            var own = fixture.NetworkHQ;
            var hostile = FactionRegistry.HQLookup.Values.FirstOrDefault(hq => hq != null && hq != own && qFaction(hq));
            bool qFaction(FactionHQ hq) => hq.faction != null && !FactionHelper.EmptyOrNoFactionOrNeutral(hq.faction.factionName);
            if (hostile == null || Spawner.i == null || !IsUnownedReviewAircraft(fixture) || LastGunShot == null || ManualMode == null)
            {
                Record("automatic_contact_fire", "FAIL: no opposing stock faction or isolated runway fixture");
                completed(false);
                yield break;
            }
            var health = Resources.FindObjectsOfTypeAll<UnitPart>().Where(part => part != null &&
                part.gameObject.activeInHierarchy && part.parentUnit == fixture).Select(part => (Part: part, HP: part.hitPoints)).ToArray();
            var air = new BatteryContactResult();
            var ground = new BatteryContactResult();
            string Evidence(BatteryContactResult result) => $"definition={result.Name};tracked={result.Seen};shots={result.Shots};" +
                $"shooters={result.FiringTurrets};sensors={result.Sensors};closest_m={result.Nearest:F0};removed={result.Removed};" +
                $"error={result.Failure};{result.Aim}";
            bool AirPassed(BatteryContactResult result) => result.FiringTurrets > 0 && result.Shots > 0 && result.Aim.Calls > 0 &&
                result.Seen && result.Removed && result.HeldWhileManual && result.ReturnedToAuto && result.PassiveAircraft;
            int airAttempts = 0;
            while (airAttempts < 2 && IsUnownedReviewAircraft(fixture) && !fixture.disabled)
            {
                air = new BatteryContactResult();
                int pass = ++airAttempts;
                yield return ReviewAutomaticContact(fixture, hostile, main[2], main[0], true, air,
                    airDistance: pass == 1 ? 1650f : 1980f, steadyAirAttempt: pass);
                Record("automatic_air_contact_attempt", $"attempt={pass};planned_distance_m={air.PlannedDistance:F0};" +
                    $"passive_aircraft={air.PassiveAircraft};initial_relative_speed_m_s={air.InitialAirSpeedDelta:F2};{Evidence(air)}");
                if (AirPassed(air) || !air.Removed) break;
            }
            bool GroundPassed(BatteryContactResult result) => result.FiringTurrets > 0 && result.Shots > 0 &&
                result.Aim.Calls > 0 && result.Seen && result.Removed;
            int attempts = 0;
            while (attempts < 2 && IsUnownedReviewAircraft(fixture) && !fixture.disabled && air.Removed)
            {
                ground = new BatteryContactResult { GroundAttempt = ++attempts };
                yield return ReviewAutomaticContact(fixture, hostile, main[1], main[0], false, ground, groundAttempt: attempts);
                Record("automatic_surface_contact_attempt", $"attempt={ground.GroundAttempt};planned_distance_m={ground.PlannedDistance:F0};" +
                    $"projected_sight_sweep_deg={ground.ProjectedSightSweep:F2};{Evidence(ground)}");
                if (GroundPassed(ground) || !ground.Removed) break;
            }
            int changes = health.Count(state => state.Part == null || Mathf.Abs(state.Part.hitPoints - state.HP) > .0001f);
            bool passed = AirPassed(air) && GroundPassed(ground) && changes == 0;
            Record("automatic_air_contact", Evidence(air) + $";held_manual={air.HeldWhileManual};returned_auto={air.ReturnedToAuto};attempts={airAttempts}");
            Record("automatic_surface_contact", Evidence(ground) + $";attempts={attempts}");
            Record("automatic_contact_fire", $"{(passed ? "PASS_STOCK_AIR_AND_GROUND_FIRE" : "FAIL")};own_hp_changes={changes}");
            bool airburst = false;
            if (air.ProximityBursts > 0 && air.Removed)
            {
                airburst = true;
                Record("native_air_proximity", $"PASS_NATIVE_AIRBURST;target={air.Name};native_proximity_bursts={air.ProximityBursts};" +
                    $"rounds_expended={air.Shots};cleaned={air.Removed};mode=automatic");
            }
            else if (IsUnownedReviewAircraft(fixture) && !fixture.disabled && air.Removed && ground.Removed)
                yield return VerifyAircraftFuseOnNearPass(fixture, hostile, main[2], valid => airburst = valid);
            var distant = new BatteryContactResult();
            float nativeLimit = NativeBattery.AutomaticRangeMeters;
            if (IsUnownedReviewAircraft(fixture) && !fixture.disabled && air.Removed && ground.Removed)
                yield return ReviewAutomaticContact(fixture, hostile, main[2], main[0], true, distant,
                    airDistance: nativeLimit * .86f, requireAirburst: false, steadyAirAttempt: 1);
            bool distantPass = AirPassed(distant) &&
                distant.Nearest >= nativeLimit * .75f && distant.Nearest <= nativeLimit;
            Record("native_extended_automatic_range", $"{(distantPass ? "PASS_NATIVE_LONG_RANGE_TRIGGER" : "FAIL")};" +
                $"configured_limit_m={nativeLimit:F0};closest_contact_m={distant.Nearest:F0};native_shots={distant.Shots};" +
                $"tracked={distant.Seen};cleaned={distant.Removed};error={distant.Failure}");
            completed(passed && airburst && distantPass);
        }
    }
}
