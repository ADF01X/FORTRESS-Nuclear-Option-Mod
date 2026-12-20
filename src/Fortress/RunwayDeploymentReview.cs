using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using HarmonyLib;
using NuclearOption.Networking;
using UnityEngine;

namespace DFB.Fortress
{
    public sealed partial class RunwayProbe
    {
        private bool deploymentsVerified;

        private IEnumerator VerifyDeploymentsThenContinue(bool framed)
        {
            if (clusterReviewOnly)
            {
                yield return VerifyClusterFromRunway();
                yield break;
            }
            if (framed) yield return CaptureRunwayFrame();
            var first = aircraft;
            bool radarVerified = FortressRadar.VerifyNativeParameters(first, out string radarProof);
            Record("radar_configuration", $"{(radarVerified ? "PASS_NATIVE_PARAMETERS" : "FAIL")};{radarProof}");
            int tested = 1;
            bool initialHealthy = RecordDeployment(first, plan, heavyReview ? 1f : PilotReviewFuel);
            int healthy = initialHealthy ? 1 : 0;
            bool impulseVerified = false;
            bool damageVerified = false;
            bool electronicCountermeasuresVerified = false;
            Aircraft opposingFixture = null;
            var headings = new List<Vector3> { plan.Rotation * Vector3.forward };
            var candidates = FindObjectsOfType<Airbase>().Where(airbase => airbase != plan.Airbase &&
                    airbase.IsServer && airbase.BuiltIn && !airbase.disabled && !airbase.AttachedAirbase &&
                    (airbase.runways?.Any(strip => strip != null && strip.Takeoff && strip.Length >= 1000f && strip.GetWidth() >= 28f) ?? false))
                .OrderBy(airbase => airbase.CurrentHQ != null && airbase.CurrentHQ != first.NetworkHQ ? 0 : 1)
                .ThenBy(airbase => airbase.name == "airbase_desert1" ? 0 : airbase.name == "airbase_city" ? 1 : 2)
                .ThenBy(airbase => airbase.name, StringComparer.Ordinal).ToArray();
            var definition = AircraftRegistry.Definition;
            var loadout = definition.aircraftParameters.StandardLoadouts.First(preset => preset.Name == PayloadRegistry.NuclearBayPreset).loadout;
            void RemoveDeploymentFixture(Aircraft fixture)
            {
                if (fixture != null && fixture != first && fixture != aircraft && fixture.IsServer && fixture.Player == null &&
                    fixture.definition == definition && IsPilotReviewScene())
                    NetworkManagerNuclearOption.i.ServerObjectManager.Destroy(fixture.Identity);
            }
            try
            {
                foreach (var airbase in candidates)
                {
                    if (tested >= 3 || aircraft != first || !IsPilotReviewScene()) break;
                    if (airbase.CurrentHQ == null) AssignUnownedTestAirfield(airbase, "Boscali");
                    if (!RunwaySpawn.TryPlan(airbase, true, out var alternative)) continue;
                    var heading = alternative.Rotation * Vector3.forward;
                    if (headings.Any(previous => Vector3.Angle(previous, heading) < 12f)) continue;

                    float fuel = tested == 1 ? PilotReviewFuel : 1f;
                    var before = FindObjectsOfType<Aircraft>().Select(item => item.GetInstanceID()).ToHashSet();
                    if (SupplyCount(airbase.CurrentHQ, definition) < 1) airbase.CurrentHQ.AddSupplyUnit(definition, 1);
                    var result = airbase.TrySpawnAircraft(null, definition, default, loadout, null, fuel);
                    if (!result.Allowed || result.Hangar != null || result.DelayedSpawn) continue;
                    var fixture = FindObjectsOfType<Aircraft>().SingleOrDefault(item =>
                        item != first && item.IsServer && item.Player == null && item.definition == definition && !before.Contains(item.GetInstanceID()));
                    if (fixture == null) continue;
                    headings.Add(heading);
                    tested++;
                    if (fixture.autopilot != null) fixture.autopilot.enabled = false;
                    foreach (var pilot in fixture.pilots) if (pilot != null) pilot.SwitchState(null);
                    var inputs = fixture.GetInputs();
                    inputs.throttle = 0f;
                    inputs.brake = 1f;
                    var monitor = fixture.GetComponent<FortressSpawnMonitor>();
                    try
                    {
                        float until = Time.realtimeSinceStartup + 7f;
                        while (fixture != null && IsPilotReviewScene() && monitor != null && !monitor.Completed && Time.realtimeSinceStartup < until)
                            yield return null;
                        bool intact = RecordDeployment(fixture, alternative, fuel);
                        if (intact) healthy++;
                        if (intact && tested == 2 && fixture.NetworkHQ != first.NetworkHQ)
                            opposingFixture = fixture;
                        if (intact && tested == 3 && IsPilotReviewScene())
                        {
                            try { damageVerified = VerifyNativeAirframeDamage(fixture, opposingFixture); }
                            catch (Exception exception) { Record("native_airframe_damage", "FAIL: " + exception.Message); }
                            impulseVerified = VerifyNativeShockwaveImpulse(fixture);
                            yield return VerifyNativeWingJammers(fixture, opposingFixture,
                                passed => electronicCountermeasuresVerified = passed);
                        }
                    }
                    finally
                    {
                        if (fixture != opposingFixture) RemoveDeploymentFixture(fixture);
                    }
                }
            }
            finally { RemoveDeploymentFixture(opposingFixture); }

            deploymentsVerified = tested == 3 && healthy == 3 && impulseVerified && damageVerified && radarVerified && electronicCountermeasuresVerified;
            Record("deployment_resilience", $"{(deploymentsVerified ? "PASS_THREE_NATIVE_RUNWAY_SPAWNS" : "FAIL_DEPLOYMENT_CHECK")};" +
                $"poses={tested};full_health={healthy};scoped_shockwave_impulse={(impulseVerified ? "verified" : "unverified")};" +
                $"native_hostile_damage={(damageVerified ? "verified" : "unverified")};native_radar={radarVerified};" +
                $"native_electronic_countermeasures={electronicCountermeasuresVerified}");
            if (!initialHealthy)
            {
                Record("result", "FAIL: primary aircraft did not retain full health during runway deployment");
                yield break;
            }
            bool machVerified = false;
            yield return VerifyNativeMachLimit(passed => machVerified = passed);
            bool landingVerified = false;
            yield return VerifyNativeHeavyLanding(passed => landingVerified = passed);
            deploymentsVerified &= machVerified && landingVerified;
            yield return VerifyHighAltitudeCondensation(first);
            if (envelopeReview)
            {
                bool envelopeVerified = false;
                yield return VerifyNativeDepartureEnvelope(first, passed => envelopeVerified = passed);
                deploymentsVerified &= envelopeVerified;
                bool extendedPullup = false, retractedPullup = false;
                yield return VerifyHighPressurePullup(first, true, passed => extendedPullup = passed);
                yield return VerifyHighPressurePullup(first, false, passed => retractedPullup = passed);
                deploymentsVerified &= extendedPullup && retractedPullup;
            }
            yield return VerifyTakeoffAndHandOff(false);
        }

        private bool RecordDeployment(Aircraft fixture, RunwaySpawn.Plan strip, float fuel)
        {
            var monitor = fixture != null ? fixture.GetComponent<FortressSpawnMonitor>() : null;
            bool passed = fixture != null && !fixture.disabled && monitor != null && monitor.Healthy &&
                          strip.Runway.AircraftOnRunway(fixture) && strip.MinimumInitialTyreGap >= .035f;
            Record("deployment_hp", $"{(passed ? "PASS_FULL_HEALTH" : "FAIL")};base={strip.Airbase.name};runway={strip.Runway.GetName(strip.Reverse)};" +
                $"fuel={fuel:F2};heading={strip.Rotation * Vector3.forward};initial_tyre_gap_m={strip.MinimumInitialTyreGap:F3}..{strip.MaximumInitialTyreGap:F3};" +
                (monitor != null ? monitor.Summary() : "initial health monitor unavailable"));
            return passed;
        }

        private bool VerifyNativeShockwaveImpulse(Aircraft fixture)
        {
            var part = fixture.GetAllParts().OfType<AeroPart>().FirstOrDefault(candidate =>
                !candidate.IsDetached() && candidate.rb != null && !candidate.rb.isKinematic && candidate.WingArea > 5f);
            if (part == null)
            {
                Record("deployment_shockwave", "FAIL: no active isolated native structural part");
                return false;
            }

            // Apply the game’s local part impulse to this disposable fixture without detonating a munition.
            const float pressure = 12f, gameBlastPower = 1.5f;
            float expected = gameBlastPower * gameBlastPower * pressure * FortressDurability.ShockwavePressureMultiplier;
            var before = part.rb.GetAccumulatedForce();
            part.TakeShockwave(part.transform.position - Vector3.right * 3f, pressure, gameBlastPower);
            var actualImpulse = (part.rb.GetAccumulatedForce() - before) * Time.fixedDeltaTime;
            float measured = actualImpulse.magnitude;
            bool passed = float.IsFinite(measured) && Mathf.Abs(measured - expected) <= Mathf.Max(.15f, .10f * expected) &&
                          Vector3.Dot(actualImpulse.normalized, Vector3.right) > .98f;
            Record("deployment_shockwave", $"{(passed ? "PASS_SCOPED_NATIVE_PART_IMPULSE" : "FAIL")};part={part.name};" +
                $"native_unscaled_ns={gameBlastPower * gameBlastPower * pressure:F3};expected_ns={expected:F3};measured_ns={measured:F3};" +
                $"positive_impulse={measured > 0f};destroyed_after_test=True");
            return VerifyNativeInfluencedObject(part) && passed;
        }

        private bool VerifyNativeInfluencedObject(AeroPart part)
        {
            var collider = part.GetComponents<Collider>().FirstOrDefault(item => item.enabled && item.attachedRigidbody == part.rb);
            var influenced = AccessTools.Inner(typeof(Shockwave), "InfluencedObject");
            var constructor = influenced == null ? null : AccessTools.Constructor(influenced, new[] { typeof(Collider) });
            var reach = influenced == null ? null : AccessTools.DeclaredMethod(influenced, "HasShockwaveReached");
            if (collider == null || constructor == null || reach == null)
            {
                Record("deployment_shockwave_recipient", "FAIL: isolated native collider recipient unavailable");
                return false;
            }

            const float propagation = 4f, pressure = 2f, sampleYield = 1000f, gameBlastPower = .50f;
            var dimensions = collider.bounds.extents;
            float radius = (dimensions.x + dimensions.y + dimensions.z) * .333f;
            float area = Mathf.PI * radius * radius;
            float reachSquared = (propagation + radius) * (propagation + radius);
            float exposure = Mathf.Clamp(Mathf.Max(gameBlastPower * gameBlastPower, reachSquared) / area, 0f, 10f) /
                             (1f + part.GetArmorProperties().blastArmor * .02f);
            float unscaled = area * Mathf.Clamp01(exposure) * pressure * 25f;
            float expected = Mathf.Min(unscaled * FortressDurability.ShockwavePressureMultiplier,
                sampleYield * 200f, 60f * part.GetMass());
            var source = collider.bounds.center - Vector3.right * 2f;
            var receiver = constructor.Invoke(new object[] { collider });
            var before = part.rb.GetAccumulatedForce();
            bool reached = (bool)reach.Invoke(receiver, new object[] { source, propagation, pressure,
                sampleYield, gameBlastPower, PersistentID.None });
            var actual = (part.rb.GetAccumulatedForce() - before) * Time.fixedDeltaTime;
            bool verified = reached && expected > .1f && Mathf.Abs(actual.magnitude - expected) <= .10f * expected &&
                            Vector3.Dot(Vector3.right, actual.normalized) > .99f;
            Record("deployment_shockwave_recipient", $"{(verified ? "PASS_SCOPED_NATIVE_SHOCKWAVE_RECIPIENT" : "FAIL")};" +
                $"reached={reached};unscaled_ns={unscaled:F3};expected_ns={expected:F3};measured_ns={actual.magnitude:F3}");
            return verified;
        }
    }
}
