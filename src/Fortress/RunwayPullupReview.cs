using System;
using System.Collections;
using System.Linq;
using HarmonyLib;
using NuclearOption.Networking;
using NuclearOption.SceneLoading;
using UnityEngine;

namespace DFB.Fortress
{
    public sealed partial class RunwayProbe
    {
        private IEnumerator VerifyHighPressurePullup(Aircraft parked, bool extended, Action<bool> completed)
        {
            Aircraft test = null;
            string error = null;
            bool removed = false;
            int samples = 0;
            float initialPitch = float.NaN, finalPitch = float.NaN, peakG = 0f, peakAlpha = 0f;
            float minHp = 100f, minEngineHp = 100f, observed = 0f, peakSpeed = 0f;
            var engineHp = AccessTools.Field(typeof(Turbofan), "hitPoints");
            bool Valid() => IsUnownedReviewAircraft(parked) && test != null && test != parked && test.IsServer &&
                test.Player == null && test.LocalSim && !test.disabled && test.CockpitRB() != null;
            try
            {
                try
                {
                    if (!IsUnownedReviewAircraft(parked)) throw new InvalidOperationException("no isolated native fixture");
                    var forward = Vector3.ProjectOnPlane(plan.Rotation * Vector3.forward, Vector3.up).normalized;
                    var right = Vector3.Cross(Vector3.up, forward);
                    var point = parked.transform.position + right * 2600f + Vector3.up * 4200f;
                    var nose = Quaternion.AngleAxis(32f, right) * forward;
                    var global = point.ToGlobalPosition();
                    float speed = 240f / Mathf.Sqrt(Mathf.Max(.03f, LevelInfo.GetAirDensity(global.y)) / 1.225f);
                    var level = NetworkSceneSingleton<LevelInfo>.i;
                    test = Spawner.i.SpawnAircraft(null, AircraftRegistry.Definition.unitPrefab, parked.loadout, PilotReviewFuel,
                        default, global, Quaternion.LookRotation(nose, Vector3.up), nose * speed + level.GetWind(global),
                        null, parked.NetworkHQ, "DFB isolated high pressure pullup", .35f, .5f);
                    if (!Valid()) throw new InvalidOperationException("aircraft spawn unavailable");
                    if (test.autopilot != null) test.autopilot.enabled = false;
                    foreach (var pilot in test.pilots) if (pilot != null) pilot.SwitchState(null);
                    test.SetFlightAssistToDefault();
                    test.gearState = LandingGear.GearState.Uninitialized;
                    test.SetGear(extended);
                }
                catch (Exception failure) { error = failure.Message; }
                if (error == null)
                {
                    yield return new WaitForFixedUpdate();
                    var parts = test.GetAllParts().Where(part => part != null).ToArray();
                    var engines = test.engineStates.OfType<Turbofan>().ToArray();
                    if (parts.Length != 35 || engines.Length != 2)
                        error = $"native registered parts not ready: {parts.Length} parts, {engines.Length} engines";
                    var strength = test.GetComponent<FortressGearStrength>();
                    float started = Time.fixedTime, lastTick = started;
                    float deadline = Time.realtimeSinceStartup + 36f;
                    while (error == null && Valid() && observed < 10f && Time.realtimeSinceStartup < deadline)
                    {
                        var input = test.GetInputs();
                        input.pitch = -1f; input.roll = input.yaw = input.brake = 0f; input.throttle = 1f;
                        test.FilterInputs();
                        yield return new WaitForFixedUpdate();
                        if (!Valid()) { error = "lost local airframe or engine control"; break; }
                        if (lastTick == Time.fixedTime) continue;
                        lastTick = Time.fixedTime; observed = lastTick - started;
                        var body = test.CockpitRB();
                        var flow = body.transform.InverseTransformDirection(body.velocity - test.GetWindVelocity());
                        float pitch = Mathf.Asin(Mathf.Clamp(body.transform.forward.y, -1f, 1f)) * Mathf.Rad2Deg;
                        float alpha = Mathf.Atan2(-flow.y, flow.z) * Mathf.Rad2Deg;
                        if (samples++ == 0) initialPitch = pitch;
                        finalPitch = pitch; peakG = Mathf.Max(peakG, Mathf.Abs(test.gForce));
                        peakAlpha = Mathf.Max(peakAlpha, Mathf.Abs(alpha)); peakSpeed = Mathf.Max(peakSpeed, flow.magnitude);
                        minHp = Mathf.Min(minHp, parts.Min(part => part == null || part.IsDetached() ? 0f : part.hitPoints));
                        minEngineHp = Mathf.Min(minEngineHp, engines.Min(engine => engine == null ? 0f : (float)engineHp.GetValue(engine)));
                        bool intactGear = strength != null && strength.Gears.Length == 3 && strength.Gears.All(gear =>
                            gear != null && FortressGearStrength.HingeFor(gear) != null &&
                            FortressGearStrength.PartFor(gear) is UnitPart part && !part.IsDetached());
                        if (!float.IsFinite(alpha) || !float.IsFinite(flow.sqrMagnitude) || minHp < 99.9f ||
                            minEngineHp < 99.9f || !intactGear || test.radarAlt < 750f ||
                            Mathf.Abs(alpha) > 32f || body.angularVelocity.magnitude > 1.2f)
                            error = "structure, engine, gear, ground clearance or flight envelope failed";
                    }
                }
            }
            finally
            {
                if (test != null && test != parked && test.Player == null && test.IsServer && IsPilotReviewScene())
                {
                    NetworkManagerNuclearOption.i.ServerObjectManager.Destroy(test.Identity);
                    removed = test == null || !test.gameObject.activeInHierarchy || !test.IsServer;
                }
            }
            bool passed = error == null && samples >= 50 && observed >= 9.9f && initialPitch < -25f &&
                finalPitch > -5f && minHp >= 99.9f && minEngineHp >= 99.9f && removed;
            Record("native_high_pressure_pullup", $"{(passed ? "PASS_NATIVE_STRUCTURE_AND_RECOVERY" : "FAIL")};" +
                $"gear_extended={extended};initial_pitch_deg={initialPitch:F2};final_pitch_deg={finalPitch:F2};" +
                $"elapsed_s={observed:F2};samples={samples};peak_g={peakG:F2};peak_alpha_deg={peakAlpha:F2};" +
                $"peak_true_speed_m_s={peakSpeed:F2};min_part_hp={minHp:F2};min_engine_hp={minEngineHp:F2};removed={removed};error={error}");
            completed(passed);
        }
    }
}
