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
        private bool clusterEmissionVerified;
        private IEnumerator VerifyAircraftFuseOnNearPass(Aircraft fixture, FactionHQ enemy, WeaponStation battery,
            Action<bool> completed)
        {
            var previous = FortressGunCollision.ReviewObserver;
            var contact = new BatteryContactResult();
            var original = fixture.weaponManager.currentWeaponStation;
            var turrets = battery.Turrets.Where(turret => turret != null && turret.GetWeapon() is Gun).ToArray();
            Unit target = null;
            int originalAmmo = battery.Ammo, bursts = 0, impacts = 0;
            bool tracked = false, cleaned = false;
            float nearestRound = float.PositiveInfinity;
            bool ValidFixture() => IsUnownedReviewAircraft(fixture) && !fixture.disabled && fixture.rb != null;
            try
            {
                target = SpawnReviewContact(fixture, enemy, battery, true, contact, 790f);
                if (target == null || target.NetworkHQ != enemy || target.definition.armorTier >= 2f) yield break;
                FortressGunCollision.ReviewObserver = trace =>
                {
                    if (trace.Owner != fixture || trace.Info != battery.WeaponInfo || trace.Round.target != target) return;
                    nearestRound = Mathf.Min(nearestRound, (trace.Round.position - target.GlobalPosition()).magnitude);
                    if (trace.ProximityBurst) bursts++;
                    if (trace.Round.impacted) impacts++;
                };
                foreach (var detector in fixture.GetComponentsInChildren<TargetDetector>(true).Where(detector => detector.activated &&
                    detector.IsOperational() && detector.GetAttachedUnit() == fixture && detector.GetScanPoint() != null))
                    NativeSensorSearch?.Invoke(detector, null);
                fixture.weaponManager.SetActiveStation(battery.Number);
                foreach (var turret in turrets)
                {
                    turret.SetManual(true);
                    turret.SetTarget(PersistentID.None, battery.Number);
                }
                // The normal contact check already proved automatic fire. Aim a real
                // shot just above this aircraft so the game's direct-impact branch
                // does not mask the separate proximity-fuse behavior.
                float deadline = Time.realtimeSinceStartup + 4.5f;
                while (ValidFixture() && target != null && !target.disabled && Time.realtimeSinceStartup < deadline)
                {
                    tracked |= fixture.NetworkHQ.GetTrackingData(target.persistentID) != null;
                    float flightTime = Vector3.Distance(target.transform.position, fixture.transform.position) /
                        battery.WeaponInfo.muzzleVelocity;
                    var targetVelocity = target.rb == null ? Vector3.zero : target.rb.velocity;
                    var ownVelocity = fixture.rb.velocity;
                    var point = target.transform.position + Vector3.up * 18f + (targetVelocity - ownVelocity) * flightTime;
                    foreach (var turret in turrets) turret.SetVector((point - turret.transform.position).normalized);
                    if (tracked && battery.Ready() && turrets.Any(turret => turret.GetWeapon() is Gun gun && !gun.Safety &&
                        gun.GetComponent<FortressGunGuard>()?.Clear() == true))
                        battery.Fire(fixture, target);
                    if (bursts != 0) break;
                    yield return null;
                }
            }
            finally
            {
                FortressGunCollision.ReviewObserver = previous;
                if (ValidFixture())
                {
                    foreach (var turret in turrets)
                    {
                        turret.SetTarget(PersistentID.None, battery.Number);
                        turret.SetManual(false);
                    }
                    if (original != null) fixture.weaponManager.SetActiveStation(original.Number);
                }
                string key = target != null ? target.definition.jsonKey : contact.Name;
                if (target != null && target.IsServer && target.Identity != null && target.NetworkHQ == enemy)
                    NetworkManagerNuclearOption.i.ServerObjectManager.Destroy(target.Identity);
                cleaned = target == null || !target.gameObject.activeInHierarchy || !target.IsServer;
                int spent = originalAmmo - battery.Ammo;
                bool passed = ValidFixture() && tracked && cleaned && spent > 0 && bursts > 0;
                Record("native_air_proximity", $"{(passed ? "PASS_NATIVE_AIRBURST" : "FAIL")};target={key};" +
                    $"native_proximity_bursts={bursts};rounds_expended={spent};cleaned={cleaned};tracked={tracked};" +
                    $"closest_observed_round_m={nearestRound:F2};impact_observations={impacts};mode=native_aimed_near_pass");
                completed(passed);
            }
        }

        private IEnumerator VerifyNativeMissileDefence(Aircraft fixture, Action<bool> completed)
        {
            var enemy = FactionRegistry.HQLookup.Values.FirstOrDefault(hq => hq != null && hq != fixture.NetworkHQ &&
                hq.faction != null && !FactionHelper.EmptyOrNoFactionOrNeutral(hq.faction.factionName));
            var launcher = Encyclopedia.i.aircraft.FirstOrDefault(definition => definition?.jsonKey == "Darkreach" &&
                definition.unitPrefab != null && definition.IsAllowed(MissionManager.AllowEventContent));
            var missilePrefab = Encyclopedia.WeaponLookup.TryGetValue("AAM2_single", out var mount) ? mount.info?.weaponPrefab : null;
            if (!IsUnownedReviewAircraft(fixture) || enemy == null || launcher == null || missilePrefab == null || NativeSensorSearch == null)
            {
                Record("native_missile_proximity", "FAIL;no isolated hostile missile fixture");
                completed(false);
                yield break;
            }
            var direction = Vector3.ProjectOnPlane(fixture.transform.forward, Vector3.up).normalized;
            var right = Vector3.Cross(Vector3.up, direction);
            var nose = fixture.weaponStations.FirstOrDefault(station => station.WeaponInfo?.name == NativeBattery.NoseInfoKey);
            var stationSlots = launcher.unitPrefab.GetComponent<Aircraft>().weaponManager.hardpointSets.Length;
            var empty = FortressLoadouts.Empty(stationSlots);
            Aircraft enemyOwner = null;
            Missile target = null;
            int bursts = 0, attributedDamageEvents = 0, attributedBlastHits = 0;
            float? initialHP = null, lastHP = null;
            bool fatalOwnDamage = false, fatalOwnProximity = false;
            bool hostileLaunchTrack = false, tracked = false, inbound = false, disabled = false, cleaned = false;
            float closest = float.PositiveInfinity, launchedAt = float.NaN;
            string error = "";
            var previous = FortressGunCollision.ReviewObserver;
            var previousDamage = FortressGunCollision.ReviewMissileDamage;
            var previousTrigger = FortressAutomaticBattery.ReviewTrigger;
            var aim = new NativeAimReview();
            bool Valid() => IsUnownedReviewAircraft(fixture) && !fixture.disabled && fixture.rb != null;
            var health = fixture.GetAllParts().Where(part => part != null && part.parentUnit == fixture)
                .Select(part => (Part: part, HP: part.hitPoints)).ToArray();
            TargetDetector[] Scanners(Aircraft aircraft) => aircraft.GetComponentsInChildren<TargetDetector>(true)
                .Where(sensor => sensor.activated && sensor.IsOperational() && sensor.GetAttachedUnit() == aircraft &&
                    sensor.GetScanPoint() != null).ToArray();
            void Scan(TargetDetector[] sensors)
            {
                foreach (var sensor in sensors)
                    if (sensor != null && sensor.IsOperational()) NativeSensorSearch.Invoke(sensor, null);
            }
            try
            {
                if (nose == null || health.Length == 0) yield break;
                var ownScanners = Scanners(fixture);
                if (ownScanners.Length == 0) { error = "Fortress native scanners unavailable"; yield break; }
                var scanner = ownScanners.OfType<FortressOpticalDetector>().FirstOrDefault()?.GetScanPoint() ?? ownScanners[0].GetScanPoint();
                Vector3 launch = default, ownerPosition = default;
                bool approach = false;
                foreach (float offset in new[] { -320f, 320f, -550f, 550f, 0f })
                {
                    launch = fixture.transform.position + direction * 4250f + Vector3.up * 1220f + right * offset;
                    ownerPosition = fixture.transform.position + direction * 18250f + Vector3.up * 4750f + right * offset;
                    var near = Vector3.Lerp(fixture.transform.position, launch, .25f);
                    if (BombTestTerrainClearance(launch) < 200f || BombTestTerrainClearance(ownerPosition) < 200f ||
                        Physics.Linecast(scanner.position, ownerPosition, PhysicsLayers.StaticsMask, QueryTriggerInteraction.Ignore) ||
                        !AnyTurretCanAim(nose, launch) || !AnyTurretCanAim(nose, near)) continue;
                    approach = true;
                    break;
                }
                if (!approach) { error = "no clear incoming missile approach"; yield break; }
                var ownerHeading = (fixture.transform.position - ownerPosition).normalized;
                enemyOwner = Spawner.i.SpawnAircraft(null, launcher.unitPrefab, empty, .30f, default, ownerPosition.ToGlobalPosition(),
                    Quaternion.LookRotation(ownerHeading, Vector3.up), ownerHeading * 145f, null, enemy, "DFB isolated native radar launcher", .15f, .75f);
                if (enemyOwner == null || enemyOwner.NetworkHQ != enemy || enemyOwner.Player != null)
                { error = "enemy radar launcher unavailable"; yield break; }
                if (enemyOwner.autopilot != null) enemyOwner.autopilot.enabled = false;
                foreach (var pilot in enemyOwner.pilots) if (pilot != null) pilot.SwitchState(null);
                float nextScan = 0f, lockBy = Time.realtimeSinceStartup + 7f;
                while (Valid() && enemyOwner != null && !enemyOwner.disabled && Time.realtimeSinceStartup < lockBy)
                {
                    if (enemy.GetTrackingData(fixture.persistentID) != null && enemy.IsTargetBeingTracked(fixture) &&
                        enemy.TryGetKnownPosition(fixture, out var known) && (known - fixture.GlobalPosition()).magnitude < 250f)
                    {
                        hostileLaunchTrack = true;
                        break;
                    }
                    if (Time.time >= nextScan)
                    {
                        Scan(Scanners(enemyOwner));
                        nextScan = Time.time + .40f;
                    }
                    yield return new WaitForFixedUpdate();
                }
                if (!hostileLaunchTrack || !Valid()) { error = "hostile native radar did not track the actual launch target"; yield break; }
                var heading = (fixture.transform.position + fixture.rb.velocity * 3.5f - launch).normalized;
                launchedAt = (launch - fixture.transform.position).magnitude;
                target = Spawner.i.SpawnMissile(missilePrefab, launch, Quaternion.LookRotation(heading, Vector3.up),
                    heading * 285f, target: fixture, owner: enemyOwner);
                if (target == null || target.NetworkHQ != enemy || target.targetID != fixture.persistentID)
                { error = "native launch did not aim at the Fortress"; yield break; }
                var hitpoints = AccessTools.Field(typeof(Missile), "hitpoints");
                initialHP = lastHP = hitpoints?.GetValue(target) as float?;
                FortressGunCollision.ReviewMissileDamage = (missile, dealer, before, remaining, proximity) =>
                {
                    if (missile != target || dealer != fixture.persistentID) return;
                    initialHP ??= before;
                    lastHP = remaining;
                    attributedDamageEvents++;
                    if (proximity) attributedBlastHits++;
                    fatalOwnDamage |= remaining <= 0f;
                    fatalOwnProximity |= proximity && remaining <= 0f;
                    disabled |= missile.disabled;
                };
                FortressGunCollision.ReviewObserver = sample =>
                {
                    if (sample.Owner == fixture && sample.ProximityBurst && sample.Round.target == target) bursts++;
                };
                FortressAutomaticBattery.ReviewTrigger = (gun, contact) =>
                {
                    if (gun.attachedUnit == fixture && contact == target) aim.Calls++;
                };
                float deadline = Time.realtimeSinceStartup + 10f;
                float nextAimSample = 0f;
                nextScan = 0f;
                while (Valid() && target != null && Time.realtimeSinceStartup < deadline)
                {
                    tracked |= fixture.NetworkHQ.GetTrackingData(target.persistentID) != null && fixture.NetworkHQ.IsTargetBeingTracked(target);
                    disabled |= target.disabled;
                    var difference = fixture.transform.position - target.transform.position;
                    closest = Mathf.Min(closest, difference.magnitude);
                    inbound |= target.targetID == fixture.persistentID && target.rb != null &&
                        Vector3.Dot(target.rb.velocity - fixture.rb.velocity, difference.normalized) > 100f;
                    if (Time.time >= nextScan)
                    {
                        Scan(ownScanners);
                        nextScan = Time.time + .24f;
                    }
                    if (Time.realtimeSinceStartup >= nextAimSample)
                    {
                        aim.Sample(nose, target);
                        nextAimSample = Time.realtimeSinceStartup + .06f;
                    }
                    if (disabled) break;
                    // Retire a missed threat while the real aircraft still has ample separation.
                    if (difference.magnitude < 850f) { error = "live inbound reached safe cleanup distance"; break; }
                    yield return new WaitForFixedUpdate();
                }
            }
            finally
            {
                FortressGunCollision.ReviewObserver = previous;
                FortressGunCollision.ReviewMissileDamage = previousDamage;
                FortressAutomaticBattery.ReviewTrigger = previousTrigger;
                foreach (var unit in new Unit[] { target, enemyOwner })
                    if (unit != null && unit.IsServer && unit.Identity != null && unit.NetworkHQ == enemy)
                        NetworkManagerNuclearOption.i.ServerObjectManager.Destroy(unit.Identity);
                cleaned = (target == null || !target.IsServer || !target.gameObject.activeInHierarchy) &&
                    (enemyOwner == null || !enemyOwner.IsServer || !enemyOwner.gameObject.activeInHierarchy);
                int ownChanges = health.Count(item => item.Part == null || Mathf.Abs(item.Part.hitPoints - item.HP) > .001f);
                bool airburst = Valid() && cleaned && hostileLaunchTrack && tracked && inbound && ownChanges == 0 && bursts > 0;
                bool intercepted = airburst && attributedDamageEvents > 0 && fatalOwnDamage && disabled && lastHP == 0f;
                Record("native_missile_proximity", $"{(airburst ? "PASS_NATIVE_MISSILE_AIRBURST" : "FAIL")};" +
                    $"target=AAM2_single;tracked={tracked};native_bursts={bursts};missile_disabled={disabled};cleaned={cleaned};{aim};" +
                    $"hostile_launcher_tracked_fortress={hostileLaunchTrack};inbound_to_fortress={inbound};initial_m={launchedAt:F0};" +
                    $"closest_m={closest:F0};own_hp_changes={ownChanges};error={error}");
                Record("native_missile_interception", $"{(intercepted ? "PASS_OWN_PROJECTILE_DESTROYED_HOSTILE_MISSILE" : "FAIL")};" +
                    $"target=AAM2_single;missile_disabled={disabled};hp_before={initialHP:F3};hp_after_own_damage={lastHP:F3};" +
                    $"own_damage_events={attributedDamageEvents};own_proximity_damage_events={attributedBlastHits};" +
                    $"fatal_own_damage={fatalOwnDamage};fatal_own_proximity={fatalOwnProximity};cleaned={cleaned}");
                completed(intercepted);
            }
        }

        private IEnumerator VerifyProjectileTravel(Aircraft fixture, WeaponStation battery, Action<bool> completed)
        {
            var prior = FortressGunCollision.ReviewObserver;
            BulletSim.Bullet round = null;
            GlobalPosition origin = default;
            float distance = 0f, speed = 0f;
            bool expired = false;
            var direction = (fixture.transform.forward + fixture.transform.up * .48f).normalized;
            var original = battery.Ammo;
            try
            {
                FortressGunCollision.ReviewObserver = trace =>
                {
                    if (trace.Owner != fixture || trace.Info != battery.WeaponInfo) return;
                    if (round == null && trace.Muzzle != null)
                    {
                        round = trace.Round;
                        origin = trace.Muzzle.position.ToGlobalPosition();
                        speed = round.velocity.magnitude;
                    }
                    if (trace.Round != round || round == null) return;
                    distance = Mathf.Max(distance, (round.position - origin).magnitude);
                    expired = !round.active && !round.impacted && round.destructTimer <= 0f;
                };
                foreach (var turret in battery.Turrets) { turret.SetVector(direction); turret.SetManual(true); }
                float triggerDeadline = Time.realtimeSinceStartup + 1.7f;
                while (round == null && IsUnownedReviewAircraft(fixture) && Time.realtimeSinceStartup < triggerDeadline)
                {
                    battery.Fire(fixture, null);
                    yield return null;
                }
                float deadline = Time.realtimeSinceStartup + 18f;
                while (round != null && round.active && IsUnownedReviewAircraft(fixture) && Time.realtimeSinceStartup < deadline)
                    yield return null;
            }
            finally
            {
                FortressGunCollision.ReviewObserver = prior;
                foreach (var turret in battery.Turrets) if (turret != null) turret.SetManual(false);
            }
            float expected = NativeBattery.ProjectileTravelMeters;
            bool passed = IsUnownedReviewAircraft(fixture) && round != null && expired &&
                Mathf.Abs(distance - expected) < expected * .06f && battery.Ammo < original;
            Record("native_projectile_travel", $"{(passed ? "PASS_NATIVE_LIFETIME" : "FAIL")};" +
                $"expected_m={expected:F0};observed_m={distance:F0};starting_speed_m_s={speed:F0};timed_out_in_flight={expired};" +
                $"automatic_limit_m={NativeBattery.AutomaticRangeMeters:F0};rounds_used={original-battery.Ammo}");
            completed(passed);
        }

        private static bool HangarTestPosition(Aircraft fixture, WeaponStation battery, out Vector3 location, out Quaternion rotation)
        {
            var forward = Vector3.ProjectOnPlane(fixture.transform.forward, Vector3.up).normalized;
            var right = Vector3.Cross(Vector3.up, forward);
            rotation = Quaternion.LookRotation(right, Vector3.up);
            foreach (float ahead in new[] { 720f, 900f, 1150f, 620f })
            foreach (float side in new[] { 120f, -120f, 195f, -195f, 285f, -285f })
            {
                var above = fixture.transform.position + forward * ahead + right * side + Vector3.up * 225f;
                if (!Physics.Raycast(above, Vector3.down, out var land, Mathf.Max(620f, fixture.radarAlt + 850f), PhysicsLayers.StaticsMask, QueryTriggerInteraction.Ignore) ||
                    land.collider.GetComponentInParent<Unit>() != null || land.collider.attachedRigidbody != null ||
                    land.normal.y < .93f || land.point.ToGlobalPosition().y < 2f || fixture.transform.position.y - land.point.y < 40f)
                    continue;
                var center = land.point + Vector3.up * 9f;
                if (Physics.OverlapBox(center, new Vector3(19f, 7.5f, 16f), rotation, ~0, QueryTriggerInteraction.Ignore)
                    .Any(collider => collider != land.collider && !(collider is TerrainCollider) && collider.bounds.max.y > land.point.y + 1f))
                    continue;
                if (Physics.Linecast(fixture.transform.position + Vector3.up * 2f, center, PhysicsLayers.StaticsMask, QueryTriggerInteraction.Ignore))
                    continue;
                if (!AnyTurretCanAim(battery, center)) continue;
                location = land.point;
                return true;
            }
            location = default;
            return false;
        }

        private IEnumerator VerifyHeavyHangarFire(Aircraft fixture, WeaponStation battery, Action<bool> completed)
        {
            var template = Encyclopedia.i.buildings.FirstOrDefault(definition => definition.jsonKey == "shelter1" &&
                definition.unitPrefab != null && definition.unitPrefab.GetComponent<Building>() != null &&
                definition.unitPrefab.GetComponentInChildren<Hangar>(true) != null);
            var enemy = FactionRegistry.HQLookup.Values.FirstOrDefault(hq => hq != null && hq != fixture.NetworkHQ &&
                hq.faction != null && !FactionHelper.EmptyOrNoFactionOrNeutral(hq.faction.factionName));
            if (!IsUnownedReviewAircraft(fixture) || template == null || enemy == null ||
                !HangarTestPosition(fixture, battery, out var location, out var rotation))
            {
                Record("native_heavy_hangar", $"FAIL;stock_template={template?.jsonKey};opposing_faction={enemy != null};safe_spawn=False");
                completed(false);
                yield break;
            }

            Building target = null;
            float nativePierceArmor = 0f, loss = 0f;
            int rounds = battery.Ammo, damagedLayers = 0;
            bool cleaned = false, tracked = false;
            var aim = new NativeAimReview();
            var original = fixture.weaponManager.currentWeaponStation;
            var previousTrigger = FortressAutomaticBattery.ReviewTrigger;
            int triggerCommands = 0;
            try
            {
                target = Spawner.i.SpawnBuilding(template.unitPrefab, location.ToGlobalPosition(), rotation, enemy,
                    null, "DFB isolated aircraft shelter " + Guid.NewGuid().ToString("N"), false, null);
                yield return new WaitForFixedUpdate();
                var parts = target == null ? Array.Empty<UnitPart>() : target.GetComponentsInChildren<UnitPart>(false)
                    .Where(part => part.parentUnit == target && part.GetComponentsInChildren<Collider>(true).Any(c => c.enabled)).ToArray();
                if (parts.Length > 0 && target.NetworkHQ == enemy)
                {
                    FortressAutomaticBattery.ReviewTrigger = (gun, contact) =>
                    {
                        if (gun.attachedUnit == fixture && gun.info == battery.WeaponInfo && contact == target)
                        { aim.Calls++; triggerCommands++; }
                    };
                    var health = parts.Select(part => part.hitPoints).ToArray();
                    nativePierceArmor = parts.Max(part => part.GetArmorProperties().pierceArmor);
                    foreach (var detector in fixture.GetComponentsInChildren<TargetDetector>(true).Where(detector => detector.activated &&
                        detector.IsOperational() && detector.GetAttachedUnit() == fixture && detector.GetScanPoint() != null))
                        NativeSensorSearch?.Invoke(detector, null);
                    // Leave this bank unselected and let native datalink assessment
                    // choose and fire at the shelter; never force its target or trigger.
                    var other = fixture.weaponStations.FirstOrDefault(station => station != battery);
                    if (other != null) fixture.weaponManager.SetActiveStation(other.Number);
                    foreach (var turret in battery.Turrets)
                    {
                        turret.SetManual(false);
                    }
                    float deadline = Time.realtimeSinceStartup + 7f;
                    float nextAimSample = 0f;
                    while (IsUnownedReviewAircraft(fixture) && target != null && Time.realtimeSinceStartup < deadline)
                    {
                        tracked |= fixture.NetworkHQ.GetTrackingData(target.persistentID) != null;
                        if (Time.realtimeSinceStartup >= nextAimSample)
                        {
                            aim.Sample(battery, target);
                            nextAimSample = Time.realtimeSinceStartup + .12f;
                        }
                        loss = parts.Select((part, i) => Mathf.Max(0f, health[i] - (part == null ? 0f : part.hitPoints))).Sum();
                        damagedLayers = parts.Select((part, i) => part == null || part.hitPoints < health[i] - .001f).Count(changed => changed);
                        if (loss > .01f || target.disabled) break;
                        yield return null;
                    }
                }
            }
            finally
            {
                FortressAutomaticBattery.ReviewTrigger = previousTrigger;
                if (IsUnownedReviewAircraft(fixture))
                {
                    foreach (var turret in battery.Turrets)
                    {
                        if (turret == null) continue;
                        turret.SetTarget(PersistentID.None, battery.Number);
                        turret.SetManual(false);
                    }
                    if (original != null) fixture.weaponManager.SetActiveStation(original.Number);
                }
                if (target != null && target.IsServer && target.Identity != null && target.NetworkHQ == enemy)
                    NetworkManagerNuclearOption.i.ServerObjectManager.Destroy(target.Identity);
                cleaned = target == null || !target.gameObject.activeInHierarchy || !target.IsServer;
            }
            rounds -= battery.Ammo;
            bool passed = IsUnownedReviewAircraft(fixture) && cleaned && rounds > 0 && damagedLayers > 0 && loss > .01f && triggerCommands > 0;
            Record("native_heavy_hangar", $"{(passed ? "PASS_NATIVE_ARMORED_SHELTER_DAMAGE" : "FAIL")};" +
                $"definition={template.jsonKey};pierce_armor={nativePierceArmor:F2};ground_AP={battery.WeaponInfo.pierceDamage:F2};rounds={rounds};" +
                $"damaged_parts={damagedLayers};hp_lost={loss:F3};tracked={tracked};cleaned={cleaned};native_automatic_triggers={triggerCommands};forced_trigger=False;" +
                $"mode=native_unselected_automatic;trigger_commands={triggerCommands};{aim}");
            if (passed)
                yield return VerifyNativeClusterFixture(fixture, template.unitPrefab, location, rotation, enemy,
                    valid => clusterEmissionVerified = valid);
            completed(passed);
        }

        private IEnumerator VerifyNativeClusterFixture(Aircraft fixture, GameObject prefab, Vector3 location,
            Quaternion rotation, FactionHQ enemy, Action<bool> completed)
        {
            var guns = fixture.weaponStations.SelectMany(station => station.Turrets).Where(turret => turret != null)
                .Select(turret => (Turret: turret, Manual: (bool)ManualMode.GetValue(turret),
                    Weapon: turret.GetWeapon(), Enabled: turret.GetWeapon() != null && turret.GetWeapon().enabled)).ToArray();
            Building target = null;
            bool pass = false;
            try
            {
                foreach (var gun in guns)
                {
                    gun.Turret.SetManual(true);
                    if (gun.Weapon != null) gun.Weapon.enabled = false;
                }
                // A killed shelter's last incoming rounds and debris still occupy
                // its old position. Use a separate clear target, on native terrain.
                bool found = false;
                foreach (float offset in new[] { 600f, -600f, 900f, -900f })
                {
                    var overhead = location + rotation * Vector3.forward * offset + Vector3.up * 1000f;
                    if (!Physics.Raycast(overhead, Vector3.down, out var ground, 2200f, PhysicsLayers.StaticsMask,
                            QueryTriggerInteraction.Ignore) || ground.normal.y < .93f || ground.point.GlobalY() < 2f ||
                        ground.collider.GetComponentInParent<Unit>() != null || ground.collider.attachedRigidbody != null)
                        continue;
                    if (Physics.OverlapBox(ground.point + Vector3.up * 9f, new Vector3(19f, 7.5f, 16f), rotation, ~0,
                            QueryTriggerInteraction.Ignore).Any(collider => collider != ground.collider &&
                            !(collider is TerrainCollider) && collider.bounds.max.y > ground.point.y + 1f)) continue;
                    location = ground.point; found = true; break;
                }
                if (!found)
                {
                    Record("native_cluster_emission", "FAIL;no separate safe cluster target location");
                    yield break;
                }
                target = Spawner.i.SpawnBuilding(prefab, location.ToGlobalPosition(), rotation, enemy, null,
                    "DFB isolated cluster target " + Guid.NewGuid().ToString("N"), false, null);
                float deadline = Time.realtimeSinceStartup + 4f;
                while (target != null && !target.disabled && !fixture.NetworkHQ.IsTargetPositionAccurate(target, 1500f) &&
                       Time.realtimeSinceStartup < deadline)
                {
                    foreach (var detector in fixture.GetComponentsInChildren<TargetDetector>(true).Where(detector =>
                        detector.activated && detector.IsOperational() && detector.GetAttachedUnit() == fixture))
                        NativeSensorSearch?.Invoke(detector, null);
                    yield return new WaitForFixedUpdate();
                }
                yield return VerifyNativeClusterEmission(fixture, target, valid => pass = valid);
            }
            finally
            {
                if (target != null && target.IsServer && target.Identity != null)
                    NetworkManagerNuclearOption.i.ServerObjectManager.Destroy(target.Identity);
                foreach (var gun in guns)
                {
                    if (gun.Turret != null) gun.Turret.SetManual(gun.Manual);
                    if (gun.Weapon != null) gun.Weapon.enabled = gun.Enabled;
                }
            }
            completed(pass);
        }

        private IEnumerator VerifyNativeClusterEmission(Aircraft fixture, Building target, Action<bool> completed)
        {
            var mount = fixture.weaponManager.hardpointSets[0].weaponOptions.FirstOrDefault(PayloadRegistry.IsOneTonConventionalMount);
            var prefab = mount?.info?.weaponPrefab;
            Missile carrier = null;
            FortressClusterEmission emission = null;
            try
            {
                Record("native_cluster_start", $"prefab={prefab != null};target={target != null};target_alive={target != null && !target.disabled};" +
                    $"target_known={target != null && fixture.NetworkHQ.IsTargetPositionAccurate(target, FortressClusterStore.TargetAreaRadiusM)}");
                if (prefab != null && target != null && !target.disabled)
                {
                    carrier = Spawner.i.SpawnMissile(prefab, target.transform.position + Vector3.up * 1900f,
                        Quaternion.LookRotation(Vector3.down, Vector3.forward), Vector3.down * 55f, target, fixture);
                    emission = carrier != null ? carrier.GetComponent<FortressClusterEmission>() : null;
                    float deadline = Time.realtimeSinceStartup + 20f;
                    float nextState = 0f;
                    while (carrier != null && !carrier.disabled && emission != null &&
                        emission.Children.Count < FortressClusterStore.SubmunitionCount && Time.realtimeSinceStartup < deadline)
                    {
                        if (Time.realtimeSinceStartup >= nextState)
                        {
                            var dispenser = carrier.GetComponent<SubmunitionDispenser>();
                            var bound = dispenser == null ? null : AccessTools.Field(typeof(SubmunitionDispenser), "missile").GetValue(dispenser) as Missile;
                            var dispensed = dispenser != null && (bool)AccessTools.Field(typeof(SubmunitionDispenser), "dispensed").GetValue(dispenser);
                            carrier.targetID.TryGetUnit(out var activeTarget);
                            Record("native_cluster_state", $"active={dispenser?.isActiveAndEnabled};bound_matches={bound == carrier};dispensed={dispensed};" +
                                $"target_matches={activeTarget == target};carrier_hq={carrier.NetworkHQ != null};children={emission.Children.Count};" +
                                $"known={target != null && carrier.NetworkHQ != null && carrier.NetworkHQ.IsTargetPositionAccurate(target, 1500f)};" +
                                $"los={target != null && target.LineOfSight(carrier.transform.position, 1000f)};" +
                                $"distance_m={(target == null ? -1f : Vector3.Distance(carrier.transform.position, target.transform.position)):F1}");
                            nextState = Time.realtimeSinceStartup + 3f;
                        }
                        yield return null;
                    }
                }
                int count = emission != null ? emission.Children.Count : 0;
                Record("native_cluster_emission", $"{(count == FortressClusterStore.SubmunitionCount ? "PASS_NATIVE_CHILD_SPAWNS" : "FAIL")};" +
                    $"actual_children={count};expected={FortressClusterStore.SubmunitionCount};" +
                    $"target_search_radius_m={FortressClusterStore.TargetAreaRadiusM};full_area_damage_not_tested=True");
                completed(count == FortressClusterStore.SubmunitionCount);
            }
            finally
            {
                if (emission != null)
                    foreach (var child in emission.Children)
                        if (child != null && child.IsServer && child.Identity != null)
                            NetworkManagerNuclearOption.i.ServerObjectManager.Destroy(child.Identity);
                if (carrier != null && carrier.IsServer && carrier.Identity != null)
                    NetworkManagerNuclearOption.i.ServerObjectManager.Destroy(carrier.Identity);
            }
        }
    }
}
