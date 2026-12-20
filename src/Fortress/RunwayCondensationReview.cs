using System;
using System.Collections;
using System.Linq;
using NuclearOption.Networking;
using UnityEngine;

namespace DFB.Fortress
{
    public sealed partial class RunwayProbe
    {
        private bool altitudeVaporVerified;

        private IEnumerator VerifyHighAltitudeCondensation(Aircraft parked)
        {
            float onset = FortressCondensation.StartMsl, full = FortressCondensation.FullDensityMsl;
            float rate = FortressCondensation.MaximumRate;
            if (!IsUnownedReviewAircraft(parked) || parked.disabled || Spawner.i == null)
            {
                Record("condensation_altitude", "FAIL: no isolated native flight fixture");
                yield break;
            }

            var definition = AircraftRegistry.Definition;
            var preset = definition.aircraftParameters.StandardLoadouts.FirstOrDefault(item => item.Name == "Fortress flight check");
            if (preset?.loadout == null)
            {
                Record("condensation_altitude", "FAIL: stock empty flight-check loadout unavailable");
                yield break;
            }

            var straight = Vector3.ProjectOnPlane(parked.transform.forward, Vector3.up).normalized;
            var side = Vector3.Cross(Vector3.up, straight);
            float parkedMsl = parked.transform.GlobalPosition().y;
            bool sampleRamp = full - onset >= 50f;
            float quarter = Mathf.Lerp(onset, full, .25f), midpoint = Mathf.Lerp(onset, full, .5f);
            var stages = new[] { (Name: "below", Altitude: onset - 65f),
                (Name: sampleRamp ? "ramp" : "threshold", Altitude: sampleRamp ? midpoint : full + 65f),
                (Name: "full", Altitude: sampleRamp ? full + 65f : full + 520f) };
            float belowDensity = FortressCondensation.DensityAtAltitude(onset - .01f);
            float onsetDensity = FortressCondensation.DensityAtAltitude(onset);
            float quarterDensity = FortressCondensation.DensityAtAltitude(quarter);
            float midpointDensity = FortressCondensation.DensityAtAltitude(midpoint);
            float fullDensity = FortressCondensation.DensityAtAltitude(full);
            float highDensity = FortressCondensation.DensityAtAltitude(30000f);
            bool validRamp = !sampleRamp || Mathf.Abs(quarterDensity - .15625f) < .001f && Mathf.Abs(midpointDensity - .50f) < .001f;
            bool validBoundary = belowDensity == 0f && onsetDensity == (onset == full ? 1f : 0f) &&
                fullDensity == 1f && highDensity == 1f && validRamp;
            Record("condensation_density_boundary", $"{(validBoundary ? "PASS_EXACT_ALTITUDE_GATE" : "FAIL")};" +
                $"onset_m={onset:F0};full_m={full:F0};just_below={belowDensity:F2};at_onset={onsetDensity:F2};" +
                $"at_quarter_m={quarter:F0};quarter_density={quarterDensity:F3};at_midpoint_m={midpoint:F0};midpoint_density={midpointDensity:F3};" +
                $"at_full={fullDensity:F2};at_30000={highDensity:F2}");
            int passed = 0, attempted = 0;
            foreach (var (stage, altitude) in stages)
            {
                bool below = stage == "below", cruise = stage == "full", ramp = stage == "ramp";
                if (below && altitude < parkedMsl + 450f) continue;
                attempted++;
                var location = (parked.transform.position + side * (cruise ? 2450f : 1870f) + Vector3.up * (altitude - parkedMsl)).ToGlobalPosition();
                Aircraft test = null;
                var evidence = new AltitudeVaporResult();
                bool Valid() => IsPilotReviewScene() && aircraft == parked && parked.Player == null && test != null &&
                    test != parked && test.IsServer && test.LocalSim && test.Player == null && test.definition == definition && !test.disabled;
                try
                {
                    test = Spawner.i.SpawnAircraft(null, definition.unitPrefab, preset.loadout, .35f, default, location,
                        Quaternion.LookRotation(straight, Vector3.up), straight * 125f, null, parked.NetworkHQ,
                        "DFB isolated condensation " + stage, .35f, .5f);
                    if (Valid())
                    {
                        if (test.autopilot != null) test.autopilot.enabled = false;
                        foreach (var pilot in test.pilots) if (pilot != null) pilot.SwitchState(null);
                        var vapor = test.GetComponent<FortressCondensation>();
                        if (vapor != null)
                            yield return SampleAltitudeVapor(test, vapor, below, cruise, Valid, evidence);
                        if (cruise && Valid() && Array.IndexOf(Environment.GetCommandLineArgs(), "-fortress-finish-revision-review") >= 0)
                            yield return ReviewOutboardTailYaw(test, Valid);
                    }
                }
                finally
                {
                    if (IsPilotReviewScene() && test != null && test != parked && test.Player == null &&
                        test.IsServer && test.definition == definition && test.Identity != null)
                        NetworkManagerNuclearOption.i.ServerObjectManager.Destroy(test.Identity);
                }
                yield return null;
                bool removed = test == null || !test.IsServer || !test.gameObject.activeInHierarchy;
                bool ready = evidence.Duration >= 2.35f && removed && evidence.MinRpm > .55f && evidence.MinSpeed > 40f;
                bool active = evidence.Particles > 0 && evidence.PerOutlet.All(count => count > 0);
                bool RateMatches(float expectedRate) => evidence.Duration > 0f && evidence.PerOutlet.All(count =>
                    count >= evidence.Duration * expectedRate * .91f && count <= evidence.Duration * expectedRate * 1.09f);
                bool fullRate = RateMatches(rate);
                bool rampRate = ramp && RateMatches(FortressCondensation.EmissionRateAtDensity(evidence.Density));
                bool expectedEmission = ramp ? evidence.MinMsl > onset && evidence.MaxMsl < full &&
                    evidence.Density > .35f && evidence.Density < .65f && rampRate :
                    evidence.MinMsl >= full && evidence.Density >= .99f && fullRate;
                bool quiet = evidence.MaxMsl < onset && evidence.PeakGroups == 0 && evidence.PeakParticles == 0 &&
                    evidence.PerOutlet.All(count => count == 0);
                bool success = ready && (below ? quiet : active && expectedEmission);
                if (success) passed++;
                string verdict = success ? (below ? "PASS_BELOW_ONSET_OFF" : "PASS_NATIVE_ALTITUDE_EMISSION") : "FAIL";
                Record("condensation_altitude", $"{verdict};stage={stage};" +
                    $"msl_m={evidence.MinMsl:F0}..{evidence.MaxMsl:F0};min_rpm={evidence.MinRpm:F3};min_speed_m_s={evidence.MinSpeed:F1};" +
                    $"density={evidence.Density:F3};sim_seconds={evidence.Duration:F2};particles={evidence.Particles};" +
                    $"six_outlet_emitted={string.Join(",", evidence.PerOutlet)};particles_s_per_outlet={evidence.Rate:F2};" +
                    $"peak_active_outlets={evidence.PeakGroups};ramp_rate_each_outlet={rampRate};full_rate_each_outlet={fullRate};fixture_removed={removed}");
            }
            altitudeVaporVerified = validBoundary && passed == attempted;
        }

        private sealed class AltitudeVaporResult
        {
            internal readonly int[] PerOutlet = new int[6];
            internal float MinMsl = float.PositiveInfinity, MaxMsl = float.NegativeInfinity;
            internal float MinSpeed = float.PositiveInfinity, MinRpm = float.PositiveInfinity;
            internal float Duration, Density;
            internal int Particles, PeakParticles, PeakGroups;
            internal float Rate => Duration > 0f ? PerOutlet.Sum() / (6f * Duration) : 0f;
        }

        private IEnumerator SampleAltitudeVapor(Aircraft test, FortressCondensation vapor, bool below, bool cruise,
            Func<bool> valid, AltitudeVaporResult evidence)
        {
            var inputs = test.GetInputs();
            if (inputs == null) yield break;
            float sampleStart = -1f;
            int[] start = new int[6];
            var deadline = Time.realtimeSinceStartup + 11f;
            while (valid() && Time.realtimeSinceStartup < deadline)
            {
                float pitch = Mathf.Asin(Mathf.Clamp(test.transform.forward.y, -1f, 1f)) * Mathf.Rad2Deg;
                inputs.throttle = 1f;
                inputs.brake = 0f;
                inputs.pitch = Mathf.Clamp((pitch - 2.5f) * .065f, -.35f, .35f);
                inputs.roll = Mathf.Clamp(-test.transform.right.y, -.20f, .20f);
                test.FilterInputs();
                evidence.PeakParticles = Mathf.Max(evidence.PeakParticles, vapor.VisibleParticles);
                evidence.PeakGroups = Mathf.Max(evidence.PeakGroups, vapor.ActiveEmissionGroups);
                if (vapor.FlightConditionsReady && (below || vapor.ActiveEmissionGroups == 6))
                {
                    if (sampleStart < 0f)
                    {
                        sampleStart = Time.fixedTime;
                        for (int outlet = 0; outlet < start.Length; outlet++) start[outlet] = vapor.ReadEmittedParticles(outlet);
                    }
                    float msl = test.transform.GlobalPosition().y;
                    evidence.MinMsl = Mathf.Min(evidence.MinMsl, msl);
                    evidence.MaxMsl = Mathf.Max(evidence.MaxMsl, msl);
                    evidence.MinRpm = Mathf.Min(evidence.MinRpm, vapor.LowestRpm);
                    evidence.MinSpeed = Mathf.Min(evidence.MinSpeed, test.speed);
                    evidence.Density = vapor.Density;
                    evidence.Particles = vapor.VisibleParticles;
                    evidence.Duration = Time.fixedTime - sampleStart;
                    for (int outlet = 0; outlet < start.Length; outlet++)
                        evidence.PerOutlet[outlet] = vapor.ReadEmittedParticles(outlet) - start[outlet];
                    if (evidence.Duration >= (cruise ? 4.1f : 2.4f)) break;
                }
                yield return null;
            }
            if (cruise && evidence.Duration >= 3.5f && evidence.Particles > 100 && valid())
                yield return CaptureHighAltitudeCloud(test, valid);
        }

        private IEnumerator CaptureHighAltitudeCloud(Aircraft test, Func<bool> valid)
        {
            var camera = SceneSingleton<CameraStateManager>.i;
            if (!Application.isFocused || Array.IndexOf(Environment.GetCommandLineArgs(), ScreenshotArgument) < 0 ||
                camera == null || camera.currentState != camera.freeState || camera.followingUnit != null || !valid()) yield break;
            var world = camera.transform.position.ToGlobalPosition();
            var rotation = camera.transform.rotation;
            float view = camera.mainCamera.fieldOfView;
            var frame = test.transform;
            var focus = frame.position - frame.forward * 38f;
            var offset = -frame.forward * 57f + frame.right * 151f + Vector3.up * 66f;
            try
            {
                camera.FocusPosition(focus, Quaternion.LookRotation(-offset, Vector3.up), offset.magnitude);
                camera.SetDesiredFoV(49f, 49f);
                yield return CaptureRunwayFrame(cloudFixture: test);
            }
            finally
            {
                if (IsPilotReviewScene() && camera != null && camera.currentState == camera.freeState && camera.followingUnit == null)
                {
                    camera.FocusPosition(world.ToLocalPosition(), rotation, 0f);
                    camera.SetDesiredFoV(view, view);
                }
            }
        }
    }
}
