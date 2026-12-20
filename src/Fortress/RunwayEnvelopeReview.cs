using System;
using System.Collections;
using System.Linq;
using HarmonyLib;
using NuclearOption.Jobs;
using NuclearOption.Networking;
using UnityEngine;

namespace DFB.Fortress
{
    public sealed partial class RunwayProbe
    {
        private static readonly bool envelopeReview =
            Array.IndexOf(Environment.GetCommandLineArgs(), "-fortress-envelope-review") >= 0;

        private IEnumerator VerifyNativeDepartureEnvelope(Aircraft parked, Action<bool> completed)
        {
            var level = NetworkSceneSingleton<LevelInfo>.i;
            if (!IsUnownedReviewAircraft(parked) || parked.disabled || Spawner.i == null ||
                level == null || !LevelInfo.airDensityChart.IsCreated)
            {
                Record("native_departure_envelope", "FAIL: no eligible isolated airborne review aircraft");
                completed(false);
                yield break;
            }

            const float hold = 1.8f, recoveryNudge = 2.2f, recoveryLimit = 10f;
            var definition = AircraftRegistry.Definition;
            var forward = Vector3.ProjectOnPlane(plan.Rotation * Vector3.forward, Vector3.up).normalized;
            var right = Vector3.Cross(Vector3.up, forward);
            var point = parked.transform.position + right * 1750f + Vector3.up * 2300f;
            var global = point.ToGlobalPosition();
            var nose = Quaternion.AngleAxis(-21f, right) * forward;
            float density = LevelInfo.GetAirDensity(global.y);
            float startSpeed = 61f / Mathf.Sqrt(Mathf.Max(.03f, density) / 1.225f);
            Vector3 wind = level.GetWind(global);
            Vector3 velocity = (forward + .15f * right).normalized * startSpeed + wind;
            Aircraft test = null;
            bool removed = false;
            bool Valid() => IsUnownedReviewAircraft(parked) && test != null && test != parked && test.IsServer &&
                test.LocalSim && test.Player == null && test.definition == definition && !test.disabled && test.CockpitRB() != null;
            string failure = null;
            int protectedSamples = 0, movingJobSamples = 0, samples = 0;
            float initialAlpha = float.NaN, initialSpeed = float.NaN, alphaEnd = float.NaN, finalSpeed = 0f;
            float peakAlpha = 0f, peakBeta = 0f, peakBodyRate = 0f, speedFloor = float.PositiveInfinity;
            float health = 100f, stable = 0f, recoverySeconds = 0f, climbEnd = 0f;
            AccessTools.FieldRef<AeroPart, PtrAllocation<AeroPartFields>> nativeFields = null;

            try
            {
                try
                {
                    if (BombTestTerrainClearance(point) < 1300f)
                        throw new InvalidOperationException("the initial local terrain clearance was below 1300 m");
                    nativeFields = AccessTools.FieldRefAccess<AeroPart, PtrAllocation<AeroPartFields>>("JobFields");
                    test = Spawner.i.SpawnAircraft(null, definition.unitPrefab, parked.loadout, heavyReview ? 1f : PilotReviewFuel,
                        default, global, Quaternion.LookRotation(nose, Vector3.up), velocity, null, parked.NetworkHQ,
                        "DFB isolated near-stall flight review", .35f, .5f);
                    if (!Valid()) failure = "native near-stall fixture did not spawn";
                }
                catch (Exception error) { failure = "native near-stall fixture: " + error.Message; }

                if (failure == null)
                {
                    if (test.autopilot != null) test.autopilot.enabled = false;
                    foreach (var pilot in test.pilots) if (pilot != null) pilot.SwitchState(null);
                    test.SetFlightAssistToDefault();
                    var parts = test.GetAllParts().Where(part => part != null).ToArray();
                    var canards = parts.OfType<AeroPart>().Where(part => part.name == "intake_R" || part.name == "intake_L").ToArray();
                    var input = test.GetInputs();
                    float started = Time.fixedTime, latest = started, nextReport = 0f;
                    float deadline = Time.realtimeSinceStartup + 26f;
                    while (failure == null && stable < 1.1f && Time.realtimeSinceStartup < deadline &&
                        Time.fixedTime - started < hold + recoveryLimit)
                    {
                        yield return new WaitForFixedUpdate();
                        if (!Valid()) { failure = "airborne fixture lost local simulation or became disabled"; break; }
                        float tick = Time.fixedTime;
                        if (tick == latest) continue;
                        float step = tick - latest, elapsed = tick - started;
                        latest = tick;
                        var body = test.CockpitRB();
                        var airflow = body.transform.InverseTransformDirection(body.velocity - test.GetWindVelocity());
                        var rates = body.transform.InverseTransformDirection(body.angularVelocity) * Mathf.Rad2Deg;
                        float alpha = Mathf.Atan2(-airflow.y, airflow.z) * Mathf.Rad2Deg;
                        float beta = Mathf.Atan2(airflow.x, Mathf.Sqrt(airflow.y * airflow.y + airflow.z * airflow.z)) * Mathf.Rad2Deg;
                        float speed = airflow.magnitude * Mathf.Sqrt(Mathf.Max(.03f, test.airDensity) / 1.225f);
                        if (!float.IsFinite(alpha) || !float.IsFinite(beta) || !float.IsFinite(speed) || !float.IsFinite(rates.sqrMagnitude))
                        {
                            failure = "non-finite native flight sample";
                            break;
                        }
                        if (samples++ == 0)
                        {
                            initialAlpha = alpha;
                            initialSpeed = speed;
                        }
                        alphaEnd = alpha;
                        finalSpeed = speed;
                        climbEnd = body.velocity.y;
                        peakAlpha = Mathf.Max(peakAlpha, Mathf.Abs(alpha));
                        peakBeta = Mathf.Max(peakBeta, Mathf.Abs(beta));
                        peakBodyRate = Mathf.Max(peakBodyRate, rates.magnitude);
                        speedFloor = Mathf.Min(speedFloor, speed);
                        health = Mathf.Min(health, parts.Min(part => part == null || part.IsDetached() ? 0f : part.hitPoints));
                        if (test.radarAlt < 550f || Mathf.Abs(alpha) > 43f || Mathf.Abs(beta) > 32f ||
                            rates.magnitude > 65f || health < 99.9f || airflow.z < 22f)
                        {
                            failure = "terrain clearance, local flow, angle, angular rate or structure left the test envelope";
                            break;
                        }

                        bool held = elapsed <= hold;
                        bool settling = elapsed >= hold + recoveryNudge;
                        input.throttle = 1f;
                        input.brake = 0f;
                        input.customAxis1 = 0f;
                        input.roll = held ? .68f : 0f;
                        input.yaw = held ? -.65f : 0f;
                        input.pitch = held ? -.85f : settling ? 0f : .25f;
                        test.FilterInputs();
                        if (held && alpha >= 13f && input.pitch > -.65f) protectedSamples++;
                        if (canards.Length == 2 && Mathf.Abs(input.pitch) >= .08f && canards.All(part =>
                        {
                            var allocation = nativeFields(part);
                            if (!allocation.IsCreated) return false;
                            ref AeroPartFields current = ref allocation.Ref();
                            return current.wingArea > .5f * part.WingArea && current.wingArea < .95f * part.WingArea &&
                                current.hasForce != JobForceType.NoForce && float.IsFinite(current.force.sqrMagnitude) &&
                                current.force.sqrMagnitude > 1f;
                        })) movingJobSamples++;
                        bool recovered = settling && Mathf.Abs(alpha) <= 11.5f && Mathf.Abs(beta) <= 10f &&
                            Mathf.Abs(rates.x) <= 9f && Mathf.Abs(rates.y) <= 7.5f && Mathf.Abs(rates.z) <= 7.5f &&
                            speed >= 60f && climbEnd >= -35f;
                        stable = recovered ? stable + step : 0f;
                        recoverySeconds = Mathf.Max(0f, elapsed - hold);
                        if (elapsed >= nextReport)
                        {
                            Record("near_stall_sample", $"t_s={elapsed:F2};alpha_deg={alpha:F2};beta_deg={beta:F2};" +
                                $"equivalent_m_s={speed:F2};radar_alt_m={test.radarAlt:F1};body_rates_deg_s={rates};" +
                                $"filtered_pitch={input.pitch:F3};filtered_roll={input.roll:F3};filtered_yaw={input.yaw:F3};" +
                                $"held_adverse_command={held};min_hp={health:F2}");
                            nextReport = elapsed + .75f;
                        }
                    }
                }
            }
            finally
            {
                if (test != null && test != parked && test.Player == null && test.IsServer &&
                    test.definition == definition && IsPilotReviewScene())
                {
                    try
                    {
                        NetworkManagerNuclearOption.i.ServerObjectManager.Destroy(test.Identity);
                        removed = test == null || !test.IsServer || !test.gameObject.activeInHierarchy;
                    }
                    catch (Exception error) { failure = "near-stall fixture cleanup: " + error.Message; }
                }
            }

            bool passed = failure == null && initialAlpha >= 15f && initialSpeed >= 47f && initialSpeed < 70f && protectedSamples >= 8 &&
                movingJobSamples >= 8 && stable >= 1.1f && health >= 99.9f && removed;
            Record("native_departure_envelope", $"{(passed ? "PASS_NATIVE_NEAR_STALL_AND_RECOVERY" : "FAIL")};" +
                $"initial_alpha_deg={initialAlpha:F2};initial_equivalent_m_s={initialSpeed:F2};peak_alpha_deg={peakAlpha:F2};" +
                $"peak_beta_deg={peakBeta:F2};peak_body_rate_deg_s={peakBodyRate:F2};min_equivalent_m_s={speedFloor:F2};" +
                $"protected_samples={protectedSamples};two_reduced_native_canard_job_samples={movingJobSamples};" +
                $"recovery_s={recoverySeconds:F2};stable_s={stable:F2};final_alpha_deg={alphaEnd:F2};final_equivalent_m_s={finalSpeed:F2};" +
                $"final_climb_m_s={climbEnd:F2};min_part_hp={health:F2};removed={removed};error={failure}");
            completed(passed);
        }
    }
}
