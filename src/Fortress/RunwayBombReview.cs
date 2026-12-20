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
        private static readonly System.Reflection.FieldInfo BombRailDirection = AccessTools.Field(typeof(MountedMissile), "railDirection");
        private static readonly System.Reflection.FieldInfo BombRailLength = AccessTools.Field(typeof(MountedMissile), "railLength");
        private static readonly System.Reflection.FieldInfo BombRailSpeed = AccessTools.Field(typeof(MountedMissile), "railSpeed");
        private static readonly System.Reflection.FieldInfo BombRailDelay = AccessTools.Field(typeof(MountedMissile), "railDelay");
        private const float BombTestClearance = 1000f;
        private const float BombTestSampleTime = 6f;

        private static float BombTestTerrainClearance(Vector3 position)
        {
            float surface = Datum.LocalSeaY;
            if (Physics.Raycast(position, Vector3.down, out var terrain, Mathf.Infinity,
                (int)PhysicsLayers.StaticsMask, QueryTriggerInteraction.Ignore))
                surface = Mathf.Max(surface, terrain.point.y);
            return position.y - surface;
        }

        private static bool HasBombReviewRail(MountedMissile store) =>
            Equals(BombRailDirection?.GetValue(store), MountedMissile.RailDirection.Down) &&
            Equals(BombRailLength?.GetValue(store), 4f) && Equals(BombRailSpeed?.GetValue(store), 12f) &&
            Equals(BombRailDelay?.GetValue(store), 0f);

        private static bool HasBombReviewMass(Missile store, Rigidbody body) =>
            store != null && body != null && ((Unit)store).definition is MissileDefinition definition &&
            Mathf.Abs(store.GetMass() - PayloadRegistry.NuclearBombMassKg) < .01f &&
            Mathf.Abs(definition.GetMass() - PayloadRegistry.NuclearBombMassKg) < .01f &&
            Mathf.Abs(((UnitDefinition)definition).mass - PayloadRegistry.NuclearBombMassKg) < .01f &&
            Mathf.Abs(body.mass - PayloadRegistry.NuclearBombMassKg) < .01f;

        private IEnumerator VerifyNativeBomb(Aircraft fixture, Action<bool> report)
        {
            string failure = null;
            var fixtureId = fixture == null ? PersistentID.None : fixture.persistentID;
            var stores = fixture == null ? Array.Empty<MountedMissile>() : fixture.GetComponentsInChildren<MountedMissile>(true)
                .Where(store => store.info != null && store.info.name == PayloadRegistry.NuclearBombKey + "_Info" &&
                    store.info.nuclear && store.GetAmmoLoaded() == 1).ToArray();
            var nuclearPrefab = stores.FirstOrDefault()?.info.weaponPrefab;
            var nuclear = nuclearPrefab == null ? null : nuclearPrefab.GetComponent<Missile>();
            var nuclearSettings = nuclearPrefab == null ? null : nuclearPrefab.GetComponent<FortressBombDynamics>();
            bool railsVerified = stores.Length == PayloadRegistry.BayMountCount && stores.All(HasBombReviewRail);
            if (!IsUnownedReviewAircraft(fixture)) failure = "offline unowned review aircraft unavailable";
            else if (!railsVerified) failure = "mounted native bay rail differs from down/4m/12m/s";
            else if (nuclear == null || nuclearSettings == null || !nuclearSettings.InterceptionProtected || nuclearSettings.CurrentHitPoints < 1_000_000f ||
                !HasBombReviewMass(nuclear, nuclear.GetComponent<Rigidbody>()) || nuclear.RCS != 0f || nuclear.definition.radarSize != 0f)
                failure = "the mounted nuclear store's private release prefab differs from the expected mass or protection";

            var conventional = Encyclopedia.WeaponLookup.Values.FirstOrDefault(PayloadRegistry.IsOneTonConventionalMount);
            var conventionalPrefab = conventional?.info?.weaponPrefab;
            var conventionalSettings = conventionalPrefab == null ? null : conventionalPrefab.GetComponent<FortressBombDynamics>();
            var conventionalMissile = conventionalPrefab == null ? null : conventionalPrefab.GetComponent<Missile>();
            bool contactFuses = nuclear != null && conventionalMissile != null && FortressBombDynamics.HasContactFuse(nuclear) &&
                FortressBombDynamics.HasContactFuse(conventionalMissile);
            if (failure == null && (conventionalSettings == null || !conventionalSettings.InterceptionProtected))
                failure = "the private conventional test prefab is unavailable or opted out of protection";
            if (failure == null && !contactFuses) failure = "custom store templates still have an arming delay or burst height";

            Missile bomb = null;
            Aircraft dropper = null;
            var railPrediction = default(FortressBombingHud.Release);
            Vector3 dropDirection = default, firstNativeVelocity = default;
            GlobalPosition firstNativePosition = default;
            float initialDown = 0f, finalDown = 0f, ballisticDown = 0f, sampled = 0f;
            float horizontalProgress = 0f, horizontalExpectedSpeed = 0f, horizontalLaunchSpeed = 0f, releasePoseError = 0f;
            float minimumClearance = 0f, mass = 0f, hitPoints = 0f, alignment = 0f, rcs = 0f, priority = 0f;
            float launchDownDot = 0f, previousPose = -1f, largestReversal = 0f;
            bool intermediatePose = false, settledPose = false;
            bool protectedHit = false, removed = false, nativeMountedRelease = false, armedAtSpawn = false;
            int blocked = 0;
            try
            {
                if (failure == null)
                {
                    Vector3 right = Vector3.ProjectOnPlane(fixture.transform.right, Vector3.up).normalized;
                    dropDirection = Vector3.ProjectOnPlane(fixture.transform.forward, Vector3.up).normalized;
                    Vector3 position = fixture.transform.position + Vector3.up * 2500f + right * 850f;
                    minimumClearance = BombTestTerrainClearance(position);
                    if (minimumClearance < BombTestClearance + 500f) failure = "insufficient clear test airspace";
                    else
                    {
                        try
                        {
                            var loadout = FortressLoadouts.Empty(fixture.weaponManager.hardpointSets.Length);
                            loadout.SetWeapon(0, conventional);
                            dropper = NetworkSceneSingleton<Spawner>.i.SpawnAircraft(null, fixture.definition.unitPrefab, loadout,
                                .32f, default, position.ToGlobalPosition(), Quaternion.LookRotation(dropDirection, Vector3.up),
                                dropDirection * 145f, null, fixture.NetworkHQ, "DFB isolated native conventional rail", .15f, .75f);
                            if (dropper != null && dropper.Player == null)
                            {
                                if (dropper.autopilot != null) dropper.autopilot.enabled = false;
                                foreach (var pilot in dropper.pilots) if (pilot != null) pilot.SwitchState(null);
                                dropper.SetGear(false);
                            }
                        }
                        catch (Exception exception) { failure = "native conventional carrier spawn: " + exception.Message; }
                        if (dropper == null && failure == null) failure = "native conventional carrier spawn failed";
                    }
                }

                bool ValidCarrier() => IsUnownedReviewAircraft(fixture) && dropper != null && dropper.IsServer && dropper.Player == null &&
                    dropper.NetworkHQ == fixture.NetworkHQ && !dropper.disabled && dropper.LocalSim && dropper.rb != null;
                WeaponStation bay = null;
                MountedMissile mount = null;
                float readyBy = Time.realtimeSinceStartup + 9f;
                while (failure == null && ValidCarrier() && Time.realtimeSinceStartup < readyBy)
                {
                    bay = dropper.weaponStations.FirstOrDefault(station => station.WeaponInfo == conventional.info);
                    if (bay != null && bay.Ammo == PayloadRegistry.BayMountCount && !bay.SafetyIsOn(dropper) && bay.Ready() &&
                        FortressBombingHud.TryNextStore(dropper, bay, out mount, out _) && HasBombReviewRail(mount)) break;
                    mount = null;
                    yield return new WaitForFixedUpdate();
                }
                if (failure == null && (!ValidCarrier() || mount == null))
                    failure = "isolated conventional mount, eight-store count or native gear safety never became ready";
                if (failure == null)
                {
                    try
                    {
                        dropper.weaponManager.SetActiveStation(bay.Number);
                        railPrediction = FortressBombingHud.PredictRailRelease(dropper.rb, mount);
                        dropper.weaponManager.Fire();
                        nativeMountedRelease = bay.Ammo == PayloadRegistry.BayMountCount - 1;
                    }
                    catch (Exception exception) { failure = "native conventional mounted launch: " + exception.Message; }
                    if (!nativeMountedRelease && failure == null) failure = "the native conventional trigger did not debit exactly one mounted store";
                }
                float launchBy = Time.realtimeSinceStartup + 4f;
                while (failure == null && ValidCarrier() && Time.realtimeSinceStartup < launchBy)
                {
                    bomb = FindObjectsOfType<Missile>().FirstOrDefault(store => store.owner == dropper && store.GetWeaponInfo() == conventional.info &&
                        !store.disabled && store.LocalSim && store.rb != null);
                    if (bomb != null)
                    {
                        firstNativeVelocity = bomb.rb.velocity;
                        firstNativePosition = bomb.GlobalPosition();
                        launchDownDot = Vector3.Dot(bomb.transform.rotation * Vector3.forward, Vector3.down);
                        armedAtSpawn = bomb.IsArmed() && bomb.IsTangible();
                        break;
                    }
                    yield return new WaitForFixedUpdate();
                }
                if (failure == null && bomb == null) failure = "native conventional rail did not spawn its actual projectile";
                if (failure == null && !armedAtSpawn) failure = "the custom store was not armed for contact at rail exit";

                float spawnTime = Time.fixedTime, wallDeadline = Time.realtimeSinceStartup + 10f;
                while (failure == null && bomb != null && IsUnownedReviewAircraft(fixture) &&
                    Time.fixedTime - spawnTime < .10f && Time.realtimeSinceStartup < wallDeadline)
                    yield return null;

                if (failure == null)
                {
                    var settings = bomb == null ? null : bomb.GetComponent<FortressBombDynamics>();
                    var body = bomb == null ? null : bomb.rb;
                    if (!ValidCarrier() || bomb == null || bomb.owner != dropper || !bomb.LocalSim ||
                        bomb.disabled || body == null || settings == null || !body.useGravity || !HasBombReviewMass(bomb, body))
                        failure = "the released native conventional test store did not initialize";
                    else
                    {
                        mass = body.mass;
                        hitPoints = settings.CurrentHitPoints;
                        rcs = bomb.RCS;
                        priority = bomb.InterceptPriority(fixture, 0f, 1f);
                        alignment = 1f;
                        horizontalExpectedSpeed = Vector3.Dot(railPrediction.Velocity, dropDirection);
                        horizontalLaunchSpeed = Vector3.Dot(firstNativeVelocity, dropDirection);
                        releasePoseError = (firstNativePosition - railPrediction.Position).magnitude;
                        if (hitPoints < 1_000_000f || rcs != 0f || priority != 0f || launchDownDot > .45f)
                            failure = "actual released conventional store differs from expected HP, RCS, priority or pose";
                        else if (horizontalExpectedSpeed < 70f || horizontalLaunchSpeed < horizontalExpectedSpeed * .85f || releasePoseError > 18f)
                            failure = "native launch did not retain the predicted aircraft forward velocity and rail position";

                        // A valid non-owner game ID exercises normal damage eligibility. Zero impact avoids the
                        // stock missile's unconditional contact fuse if the protection regression is present.
                        var dealer = FindObjectsOfType<Unit>().FirstOrDefault(unit => unit != fixture && unit != dropper && unit != bomb &&
                            unit.IsServer && !unit.persistentID.NotValid);
                        if (failure == null && dealer == null) failure = "no valid independent game damage source ID";
                        if (failure == null)
                        {
                            try
                            {
                                var armor = bomb.GetArmorProperties();
                                int before = settings.BlockedCombatHits;
                                bomb.TakeDamage(armor.pierceArmor + Mathf.Max(armor.pierceTolerance, .1f) * 25f,
                                    0f, 1f, 0f, 0f, dealer.persistentID);
                                blocked = settings.BlockedCombatHits - before;
                                protectedHit = blocked > 0 && !bomb.disabled && Mathf.Abs(settings.CurrentHitPoints - hitPoints) < .01f;
                            }
                            catch (Exception exception) { failure = "native synthetic damage check: " + exception.Message; }
                            if (failure == null && !protectedHit) failure = "synthetic game damage was not blocked";
                        }

                        float started = Time.fixedTime;
                        initialDown = -body.velocity.y;
                        while (failure == null && sampled < BombTestSampleTime)
                        {
                            if (!IsUnownedReviewAircraft(fixture) || bomb == null || bomb.disabled || !bomb.LocalSim || body == null)
                            { failure = "isolated store or owning fixture ceased native simulation"; break; }
                            minimumClearance = Mathf.Min(minimumClearance, BombTestTerrainClearance(body.position));
                            horizontalProgress = Vector3.Dot(bomb.GlobalPosition() - firstNativePosition, dropDirection);
                            if (minimumClearance < BombTestClearance)
                            { failure = "test clearance margin reached"; break; }
                            if (Time.fixedTime - spawnTime >= 8f || Time.realtimeSinceStartup >= wallDeadline)
                            { failure = "bounded conventional fall sample timed out"; break; }
                            sampled = Time.fixedTime - started;
                            float pose = Vector3.Dot(body.rotation * Vector3.forward, Vector3.down);
                            if (Time.fixedTime-spawnTime >= FortressBombDynamics.ReleaseTurnSeconds + .13f)
                            {
                                settledPose = true;
                                alignment = Mathf.Min(alignment, pose);
                            }
                            else if (pose > .38f && pose < .91f) intermediatePose = true;
                            largestReversal = Mathf.Max(largestReversal,previousPose-pose);
                            previousPose = pose;
                            finalDown = -body.velocity.y;
                            if (sampled < BombTestSampleTime) yield return null;
                        }
                        ballisticDown = initialDown - Physics.gravity.y * sampled;
                        float minimumSpeedGain = Mathf.Min(10f, settings.ConfiguredTerminalSpeed * .3f);
                        if (failure == null && (!intermediatePose || !settledPose || largestReversal > .025f ||
                            alignment <= .99f || finalDown < initialDown + minimumSpeedGain ||
                            finalDown >= ballisticDown - 5f || horizontalProgress < 70f))
                            failure = "native release lacked an eased turn, stable nose-down attitude or expected fall";
                    }
                }
            }
            finally
            {
                if (bomb != null)
                {
                    try
                    {
                        if (bomb.IsServer && bomb.Identity != null && dropper != null && bomb.NetworkownerID == dropper.persistentID)
                            NetworkManagerNuclearOption.i.ServerObjectManager.Destroy(bomb.Identity);
                    }
                    catch (Exception exception) { failure = "native conventional despawn: " + exception.Message; }
                    removed = bomb == null || !bomb.gameObject.activeInHierarchy || !bomb.IsServer;
                    if (!removed && failure == null) failure = "native conventional test store did not despawn";
                }
                if (dropper != null && dropper.persistentID != fixtureId && dropper.Player == null && dropper.IsServer && dropper.Identity != null)
                {
                    try { NetworkManagerNuclearOption.i.ServerObjectManager.Destroy(dropper.Identity); }
                    catch (Exception exception) { failure = "native conventional carrier despawn: " + exception.Message; }
                    if (dropper != null && dropper.IsServer && dropper.gameObject.activeInHierarchy && failure == null)
                        failure = "native conventional carrier did not despawn";
                }
            }

            bool passed = failure == null && removed;
            Record("native_bomb", $"{(passed ? "PASS_NATIVE_CONVENTIONAL_FALL_AND_PROTECTION" : "FAIL")};" +
                $"sample=conventional_only;mounted_nuclear={stores.Length};mounted_rails_verified={railsVerified};" +
                $"rail_down_m={(railsVerified ? 4 : 0)};rail_speed_m_s={(railsVerified ? 12 : 0)};" +
                $"mass_kg={mass:F1};rcs={rcs:F5};hp={hitPoints:F0};intercept_priority={priority:F4};protected_hits={blocked};" +
                $"launch_nose_down_dot={launchDownDot:F4};intermediate_pitch_seen={intermediatePose};max_reverse_step={largestReversal:F4};" +
                $"min_nose_down_dot={alignment:F4};initial_down_m_s={initialDown:F2};final_down_m_s={finalDown:F2};" +
                $"gravity_only_down_m_s={ballisticDown:F2};sim_seconds={sampled:F2};min_clearance_m={minimumClearance:F1};" +
                $"native_mounted_release={nativeMountedRelease};predicted_launch_forward_m_s={horizontalExpectedSpeed:F2};" +
                $"actual_launch_forward_m_s={horizontalLaunchSpeed:F2};rail_position_error_m={releasePoseError:F2};" +
                $"forward_m={horizontalProgress:F2};launch_velocity={firstNativeVelocity};contact_fuses={contactFuses};armed_at_spawn={armedAtSpawn};" +
                $"configured_terminal_m_s={(conventionalSettings == null ? 0f : conventionalSettings.ConfiguredTerminalSpeed):F1};removed={removed};error={failure}");
            report(passed);
        }
    }
}
