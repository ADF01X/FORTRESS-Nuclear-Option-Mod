using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using NuclearOption.Networking;
using UnityEngine;

namespace DFB.Fortress
{
    public sealed partial class RunwayProbe
    {
        private IEnumerator VerifyNativeHeavyLanding(Action<bool> report)
        {
            var parked = aircraft;
            var definition = AircraftRegistry.Definition;
            var preset = definition?.aircraftParameters.StandardLoadouts.FirstOrDefault(loadout => loadout.Name == PayloadRegistry.NuclearBayPreset);
            if (!IsUnownedReviewAircraft(parked) || preset?.loadout == null || plan.Runway == null || Spawner.i == null ||
                NativeLandingGear.UnloadedTyreBottoms.Length != 3)
            {
                Record("native_heavy_landing", "FAIL: isolated runway or full-load landing loadout unavailable");
                report(false);
                yield break;
            }

            var forward = plan.Rotation * Vector3.forward;
            var up = plan.Rotation * Vector3.up;
            var aim = plan.Position.ToLocalPosition() + forward * 520f;
            if (!Physics.Raycast(aim + Vector3.up * 24f, Vector3.down, out var runway, 55f,
                (int)PhysicsLayers.StaticsMask, QueryTriggerInteraction.Ignore) || Vector3.Dot(up, runway.normal) < .98f)
            {
                Record("native_heavy_landing", "FAIL: no suitable pavement at the isolated landing point");
                report(false);
                yield break;
            }
            float rootClearance = -NativeLandingGear.UnloadedTyreBottoms.Min(foot => (plan.Rotation * foot).y);
            var position = (runway.point + Vector3.up * (rootClearance + .65f)).ToGlobalPosition();
            const float descent = 6f;
            Aircraft test = null;
            bool Valid() => IsPilotReviewScene() && test != null && test != parked && test.IsServer && test.LocalSim &&
                test.Player == null && test.definition == definition && !test.disabled;
            var wheelContacts = new HashSet<LandingGear>();
            var brokenHinges = new HashSet<Transform>();
            var nativeBreaks = new List<string>();
            LandingGear[] observedGears = null;
            Action<LandingGear> recordBreak = null;
            string failure = null;
            float touchdownSink = float.NaN, peakCompression = 0f, grossMass = 0f, minimumGearHp = 100f, minimumHullHp = 100f;
            float recentNormalSpeed = descent, stableContactTime = 0f;
            int overloadProtected = 0, connected = 0, joints = 0, expectedJoints = 0, noseJoints = 0, expectedNoseJoints = 0;
            float minimumLiveJointForce = 0f, minimumLiveJointTorque = 0f;
            float minimumNoseJointForce = 0f, minimumNoseJointTorque = 0f;
            bool removed = false, grounded = false;

            try
            {
                try
                {
                    test = Spawner.i.SpawnAircraft(null, definition.unitPrefab, preset.loadout, 1f, default, position, plan.Rotation,
                        forward * 38f - up * descent, null, parked.NetworkHQ, "DFB isolated heavy touchdown review", .35f, .5f);
                    if (!Valid()) failure = "native heavy-landing fixture was not available";
                }
                catch (Exception exception) { failure = "native heavy-landing spawn: " + exception.Message; }

                if (failure == null)
                {
                    if (test.autopilot != null) test.autopilot.enabled = false;
                    foreach (var pilot in test.pilots) if (pilot != null) pilot.SwitchState(null);
                    test.gearState = LandingGear.GearState.Uninitialized;
                    test.SetGear(true);
                    test.GetInputs().throttle = 0f;
                    test.GetInputs().brake = 1f;
                    var strength = test.GetComponent<FortressGearStrength>();
                    if (strength?.Gears?.Length != 3) failure = "native reinforced gear assembly unavailable";
                    else
                    {
                        grossMass = test.GetMass();
                        var gears = strength.Gears;
                        expectedJoints = gears.Select(FortressGearStrength.PartFor).Where(part =>
                            part != null && (part.name == "gearbay_L" || part.name == "gearbay_R")).Sum(part => part.Joints.Length);
                        expectedNoseJoints = gears.Select(FortressGearStrength.PartFor).Single(part => part.name == "cockpit").Joints.Length;
                        recordBreak = gear =>
                        {
                            var support = FortressGearStrength.PartFor(gear);
                            var hinge = FortressGearStrength.HingeFor(gear);
                            int supportJoints = support?.Joints?.Length ?? 0;
                            int liveSupportJoints = support?.Joints?.Count(joint => joint.joint != null && joint.joint.connectedBody != null) ?? 0;
                            var parent = support == null ? null : HarmonyLib.AccessTools.Field(typeof(UnitPart), "attachInfo")?.GetValue(support);
                            var attachedTo = parent == null ? null : HarmonyLib.AccessTools.Field(parent.GetType(), "parentPart")?.GetValue(parent) as UnitPart;
                            float offset = float.NaN;
                            if (parent != null && attachedTo?.xform != null && support.xform != null &&
                                HarmonyLib.AccessTools.Field(parent.GetType(), "localPosition")?.GetValue(parent) is Vector3 initial)
                                offset = Vector3.Distance(initial, attachedTo.xform.InverseTransformPoint(support.xform.position));
                            nativeBreaks.Add($"leg={gear.name},state={test.gearState},deployed={test.gearDeployed}," +
                                $"support={support?.name},support_hp={support?.hitPoints:F2},support_detached={support?.IsDetached()}," +
                                $"support_parent={attachedTo?.name},support_offset_m={offset:F3},live_support_joints={liveSupportJoints}/{supportJoints}," +
                                $"compression_m={FortressGearStrength.CompressionFor(gear):F3}," +
                                $"hinge_x_deg={hinge?.localEulerAngles.x:F2},overload_rejection={strength.LastRejectedOverload ?? "none"}");
                            if (hinge != null) brokenHinges.Add(hinge);
                        };
                        observedGears = gears;
                        foreach (var gear in observedGears) gear.onGearBreak += recordBreak;
                        float started = Time.fixedTime, previousTick = started;
                        float deadline = Time.realtimeSinceStartup + 10f;
                        while (Valid() && Time.fixedTime - started < 5f && Time.realtimeSinceStartup < deadline)
                        {
                            yield return null;
                            if (Time.fixedTime == previousTick || !Valid()) continue;
                            float delta = Time.fixedTime - previousTick;
                            previousTick = Time.fixedTime;
                            connected = 0;
                            int currentContacts = 0;
                            joints = 0;
                            noseJoints = 0;
                            minimumLiveJointForce = float.PositiveInfinity;
                            minimumLiveJointTorque = float.PositiveInfinity;
                            minimumNoseJointForce = float.PositiveInfinity;
                            minimumNoseJointTorque = float.PositiveInfinity;
                            float normalSpeed = -Vector3.Dot(test.CockpitRB().velocity, up);
                            foreach (var gear in gears)
                            {
                                if (gear == null || !gear.isActiveAndEnabled) continue;
                                var support = FortressGearStrength.PartFor(gear);
                                var hinge = FortressGearStrength.HingeFor(gear);
                                if (support == null || support.IsDetached() || hinge == null || hinge.parent == null ||
                                    hinge.GetComponent<Rigidbody>() != null) continue;
                                connected++;
                                var compression = FortressGearStrength.CompressionFor(gear);
                                var contact = FortressGearStrength.ContactFor(gear);
                                if (compression > .025f && contact == runway.collider)
                                {
                                    wheelContacts.Add(gear);
                                    currentContacts++;
                                }
                                peakCompression = Mathf.Max(peakCompression, compression);
                                minimumGearHp = Mathf.Min(minimumGearHp, support.hitPoints);
                                foreach (var partJoint in support.Joints)
                                {
                                    var joint = partJoint.joint;
                                    if (joint == null || joint.connectedBody == null || joint.breakForce <= 0f || joint.breakTorque <= 0f) continue;
                                    if (support.name == "cockpit")
                                    {
                                        noseJoints++;
                                        minimumNoseJointForce = Mathf.Min(minimumNoseJointForce, joint.breakForce);
                                        minimumNoseJointTorque = Mathf.Min(minimumNoseJointTorque, joint.breakTorque);
                                    }
                                    else
                                    {
                                        joints++;
                                        minimumLiveJointForce = Mathf.Min(minimumLiveJointForce, joint.breakForce);
                                        minimumLiveJointTorque = Mathf.Min(minimumLiveJointTorque, joint.breakTorque);
                                    }
                                }
                            }
                            if (currentContacts > 0 && !float.IsFinite(touchdownSink))
                                touchdownSink = Mathf.Max(normalSpeed, recentNormalSpeed);
                            stableContactTime = currentContacts == 3 && Mathf.Abs(normalSpeed) < 1f ? stableContactTime + delta : 0f;
                            overloadProtected = strength.OverloadProtectionApplications;
                            minimumHullHp = Mathf.Min(minimumHullHp, test.GetAllParts().Where(part => part != null).Min(part => part.hitPoints));
                            recentNormalSpeed = normalSpeed;
                            grounded = stableContactTime >= .35f && test.gearState == LandingGear.GearState.LockedExtended;
                            if (grounded || connected != 3 || minimumHullHp < 90f) break;
                        }
                        if (!Valid()) failure = "airframe or review scene unavailable during hard landing";
                    }
                }
            }
            finally
            {
                if (observedGears != null)
                    foreach (var gear in observedGears)
                        if (gear != null) gear.onGearBreak -= recordBreak;
                if (test != null && test != parked && test.Player == null && test.IsServer && test.definition == definition && IsPilotReviewScene())
                {
                    foreach (var hinge in brokenHinges)
                        if (hinge != null && hinge.parent == null && hinge.GetComponent<Rigidbody>() != null)
                            Destroy(hinge.gameObject);
                    NetworkManagerNuclearOption.i.ServerObjectManager.Destroy(test.Identity);
                    removed = test == null || !test.IsServer || !test.gameObject.activeInHierarchy;
                }
            }

            bool passed = failure == null && grounded && removed && grossMass > 85_000f &&
                touchdownSink >= 5.5f && touchdownSink <= 9f && connected == 3 && wheelContacts.Count == 3 &&
                expectedJoints >= 2 && joints == expectedJoints && expectedNoseJoints == 2 && noseJoints == expectedNoseJoints &&
                nativeBreaks.Count == 0 && minimumGearHp >= 99.8f && minimumHullHp >= 95f;
            Record("native_heavy_landing", $"{(passed ? "PASS_THREE_NATIVE_LEGS_UNBROKEN_AT_HEAVY_TOUCHDOWN" : "FAIL")};" +
                $"mass_kg={grossMass:F0};touchdown_sink_m_s={touchdownSink:F2};native_legs_connected={connected};" +
                $"runway_contact_legs={wheelContacts.Count};live_main_gear_joints={joints}/{expectedJoints};" +
                $"min_live_joint_break_force_n={minimumLiveJointForce:F0};min_live_joint_break_torque_nm={minimumLiveJointTorque:F0};" +
                $"live_nose_gear_joints={noseJoints}/{expectedNoseJoints};min_nose_joint_break_force_n={minimumNoseJointForce:F0};" +
                $"min_nose_joint_break_torque_nm={minimumNoseJointTorque:F0};" +
                $"maximum_compression_m={peakCompression:F2};" +
                $"minimum_gear_support_hp={minimumGearHp:F2};minimum_hull_hp={minimumHullHp:F2};" +
                $"overload_protection_ticks={overloadProtected};stable_ground_contact_s={stableContactTime:F2};" +
                $"native_break_events=[{string.Join(" | ", nativeBreaks)}];removed={removed};error={failure}");
            report(passed);
        }
    }
}
