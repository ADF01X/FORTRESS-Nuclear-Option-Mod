using System;
using System.Collections;
using UnityEngine;

namespace DFB.Fortress
{
    public sealed partial class RunwayProbe
    {
        private bool lateralReviewActive;
        private Vector2 lateralReviewInputs;

        private struct ManeuverSample
        {
            internal Quaternion Attitude;
            internal Vector3 BodyRates;
            internal float Bank, Heading, Pitch, Slip, Airspeed, Altitude;
            internal float RollRate => -BodyRates.z;
            internal float YawRate => BodyRates.y;
        }

        private string SampleManeuver(Aircraft fixture, out ManeuverSample sample)
        {
            sample = default;
            if (!IsUnownedReviewAircraft(fixture) || !fixture.LocalSim || fixture.disabled || fixture.CockpitRB() == null)
                return "unowned aircraft is no longer flying in the offline test";

            var body = fixture.CockpitRB();
            var frame = body.transform;
            var air = frame.InverseTransformDirection(body.velocity - fixture.GetWindVelocity());
            sample.Attitude = body.rotation;
            sample.BodyRates = frame.InverseTransformDirection(body.angularVelocity) * Mathf.Rad2Deg;
            sample.Bank = Mathf.Atan2(-frame.right.y, frame.up.y) * Mathf.Rad2Deg;
            sample.Heading = Mathf.Atan2(frame.forward.x, frame.forward.z) * Mathf.Rad2Deg;
            sample.Pitch = Mathf.Asin(Mathf.Clamp(frame.forward.y, -1f, 1f)) * Mathf.Rad2Deg;
            sample.Slip = Mathf.Atan2(air.x, Mathf.Sqrt(air.y * air.y + air.z * air.z)) * Mathf.Rad2Deg;
            sample.Airspeed = air.magnitude;
            sample.Altitude = fixture.radarAlt;
            if (!float.IsFinite(sample.Airspeed) || !float.IsFinite(sample.BodyRates.sqrMagnitude) || !float.IsFinite(sample.Altitude))
                return "non-finite aircraft motion";
            if (sample.Altitude < 7f || sample.Airspeed < 42f || air.z < 30f)
                return "airborne clearance or forward airspeed left the review envelope";
            if (Mathf.Abs(sample.Bank) > 58f || Mathf.Abs(sample.Pitch) > 34f || Mathf.Abs(sample.Slip) > 27f ||
                Mathf.Abs(sample.RollRate) > 65f || Mathf.Abs(sample.YawRate) > 48f)
                return "attitude, sideslip or angular rate left the review envelope";
            return null;
        }

        private void RecordManeuverSample(string axis, float seconds, Aircraft fixture, ManeuverSample sample)
        {
            var input = fixture.GetInputs();
            Record("maneuver_sample", $"axis={axis};t_s={seconds:F2};raw_roll={lateralReviewInputs.x:F3};raw_yaw={lateralReviewInputs.y:F3};" +
                $"filtered_roll={input.roll:F3};filtered_yaw={input.yaw:F3};pitch_input={input.pitch:F3};" +
                $"bank_deg={sample.Bank:F2};heading_deg={sample.Heading:F2};pitch_deg={sample.Pitch:F2};beta_deg={sample.Slip:F2};" +
                $"roll_rate_deg_s={sample.RollRate:F2};yaw_rate_deg_s={sample.YawRate:F2};pitch_rate_deg_s={sample.BodyRates.x:F2};" +
                $"airspeed_m_s={sample.Airspeed:F2};radar_alt_m={sample.Altitude:F2};orientation={sample.Attitude}");
        }

        private IEnumerator MeasureNativeManeuver(Aircraft fixture, bool roll, Action<bool, float> complete)
        {
            const float pulse = 1.25f, recovery = 2.25f;
            string axis = roll ? "roll" : "yaw";
            string failure = SampleManeuver(fixture, out var start);
            var sample = start;
            var command = roll ? new Vector2(.65f, 0f) : new Vector2(0f, .70f);
            float firstTick = Time.fixedTime, lastTick = firstTick, observed = 0f, nextLog = 0f;
            float deadline = Time.realtimeSinceStartup + 12f;
            float peakRate = 0f, peakExcursion = 0f, peakSlip = 0f, maxApplied = 0f;
            int samples = 0;
            if (failure == null) lateralReviewInputs = command;
            while (failure == null && observed < pulse + recovery && Time.realtimeSinceStartup < deadline)
            {
                yield return null;
                if (Time.fixedTime == lastTick) continue;
                lastTick = Time.fixedTime;
                observed = lastTick - firstTick;
                failure = SampleManeuver(fixture, out sample);
                if (failure != null) break;

                var input = fixture.GetInputs();
                if (observed <= pulse)
                {
                    maxApplied = Mathf.Max(maxApplied, roll ? input.roll : input.yaw);
                    peakRate = Mathf.Max(peakRate, roll ? sample.RollRate : sample.YawRate);
                }
                float change = roll ? Mathf.DeltaAngle(start.Bank, sample.Bank) : Mathf.DeltaAngle(start.Heading, sample.Heading);
                peakExcursion = Mathf.Max(peakExcursion, change);
                peakSlip = Mathf.Max(peakSlip, Mathf.Abs(sample.Slip));
                samples++;
                if (observed >= nextLog)
                {
                    RecordManeuverSample(axis, observed, fixture, sample);
                    nextLog = observed + .45f;
                }
                if (observed >= pulse) lateralReviewInputs = Vector2.zero;
            }

            lateralReviewInputs = Vector2.zero;
            float primary = Mathf.Abs(roll ? sample.RollRate : sample.YawRate);
            float secondary = Mathf.Abs(roll ? sample.YawRate : sample.RollRate);
            float minResponse = roll ? 3.5f : 1.75f;
            bool responded = maxApplied >= .025f && peakRate >= minResponse && peakExcursion >= (roll ? 3f : 1.65f);
            bool settled = primary <= Mathf.Max(3.5f, peakRate * .50f) && primary <= 9f && secondary <= 9f && Mathf.Abs(sample.Slip) <= 10f;
            if (failure == null && (samples < 16 || observed < pulse + recovery)) failure = "insufficient native flight samples";
            if (failure == null && !responded) failure = "airframe did not measurably respond in the commanded direction";
            if (failure == null && !settled) failure = "lateral rates or sideslip did not settle after the input was released";
            Record("maneuver_" + axis, $"{(failure == null ? "PASS_NATIVE_INPUT_AND_RECOVERY" : "FAIL: " + failure)};" +
                $"samples={samples};filtered_input_max={maxApplied:F3};commanded_rate_peak_deg_s={peakRate:F2};excursion_deg={peakExcursion:F2};" +
                $"settled_primary_deg_s={primary:F2};settled_cross_axis_deg_s={secondary:F2};beta_peak_deg={peakSlip:F2};" +
                $"beta_final_deg={sample.Slip:F2};final_radar_alt_m={sample.Altitude:F2};alive={IsUnownedReviewAircraft(fixture) && !fixture.disabled}");
            complete(failure == null, peakRate);
        }

        private IEnumerator MeasureSustainedReversal(Aircraft fixture, bool roll, Action<bool> complete)
        {
            const float hold = 2f, reverse = 1.8f, recovery = 2.4f;
            string axis = roll ? "roll" : "yaw";
            string failure = SampleManeuver(fixture, out var sample);
            float initialAirspeed = sample.Airspeed;
            float elapsed = 0f, firstTick = Time.fixedTime, lastTick = firstTick;
            float deadline = Time.realtimeSinceStartup + 15f;
            var command = roll ? new Vector2(.65f, 0f) : new Vector2(0f, .70f);
            float heldRate = 0f, reversedRate = 0f, peakSlip = 0f, reversalLatency = -1f;
            int heldSamples = 0, reversedSamples = 0, recoverySamples = 0;
            if (failure == null) lateralReviewInputs = command;
            try
            {
                while (failure == null && elapsed < hold + reverse + recovery && Time.realtimeSinceStartup < deadline)
                {
                    yield return null;
                    if (Time.fixedTime == lastTick) continue;
                    lastTick = Time.fixedTime;
                    elapsed = lastTick - firstTick;
                    failure = SampleManeuver(fixture, out sample);
                    if (failure != null) break;

                    float rate = roll ? sample.RollRate : sample.YawRate;
                    peakSlip = Mathf.Max(peakSlip, Mathf.Abs(sample.Slip));
                    if (elapsed <= hold && elapsed >= hold - .65f)
                    {
                        heldSamples++;
                        heldRate += rate;
                    }
                    if (elapsed > hold && elapsed <= hold + reverse)
                    {
                        if (reversalLatency < 0f && rate < -1f) reversalLatency = elapsed - hold;
                        if (elapsed >= hold + reverse - .65f)
                        {
                            reversedSamples++;
                            reversedRate -= rate;
                        }
                    }
                    if (elapsed > hold + reverse) recoverySamples++;

                    lateralReviewInputs = elapsed < hold ? command : elapsed < hold + reverse ? -command : Vector2.zero;
                }
            }
            finally { lateralReviewInputs = Vector2.zero; }

            float sustainedMean = heldSamples > 0 ? heldRate / heldSamples : 0f;
            float reversedMean = reversedSamples > 0 ? reversedRate / reversedSamples : 0f;
            float settledRate = Mathf.Abs(roll ? sample.RollRate : sample.YawRate);
            float crossRate = Mathf.Abs(roll ? sample.YawRate : sample.RollRate);
            float minimumRate = roll ? 3.5f : 1.75f;
            if (failure == null && (elapsed < hold + reverse + recovery || heldSamples < 10 || reversedSamples < 10 || recoverySamples < 15))
                failure = "insufficient native sustained command, reversal or recovery samples";
            if (failure == null && (sustainedMean < minimumRate || reversedMean < minimumRate || reversalLatency < 0f || reversalLatency > 1.25f))
                failure = "native sustained input or direct reversal did not reach the commanded rate";
            if (failure == null && (settledRate > 4f || crossRate > 9f || Mathf.Abs(sample.Slip) > 10f))
                failure = "lateral rates or sideslip did not recover after prolonged input and reversal";
            Record("maneuver_reversal_" + axis, $"{(failure == null ? "PASS_NATIVE_HOLD_REVERSAL_AND_RECOVERY" : "FAIL: " + failure)};" +
                $"start_air_speed_m_s={initialAirspeed:F2};held_rate_deg_s={sustainedMean:F2};reverse_rate_deg_s={reversedMean:F2};" +
                $"reversal_latency_s={reversalLatency:F2};settled_rate_deg_s={settledRate:F2};settled_cross_rate_deg_s={crossRate:F2};" +
                $"beta_peak_deg={peakSlip:F2};beta_final_deg={sample.Slip:F2};final_radar_alt_m={sample.Altitude:F2};" +
                $"held_samples={heldSamples};reverse_samples={reversedSamples};neutral_samples={recoverySamples}");
            complete(failure == null);
        }

        private IEnumerator VerifyNativeManeuvers(Aircraft fixture, Action<bool> complete)
        {
            Record("maneuver_scope", "native lateral command pulse, sustained hold, reversal and release after verified liftoff");
            bool rollPassed = false, yawPassed = false;
            float rollPeak = 0f, yawPeak = 0f;
            yield return MeasureNativeManeuver(fixture, true, (passed, peak) => { rollPassed = passed; rollPeak = peak; });

            // Bring the wings close to level with ordinary roll input so yaw starts from a measured shallow bank.
            string failure = SampleManeuver(fixture, out var sample);
            float levelBy = Time.time + 3f, deadline = Time.realtimeSinceStartup + 10f;
            while (failure == null && Mathf.Abs(sample.Bank) > 6f && Time.time < levelBy && Time.realtimeSinceStartup < deadline)
            {
                lateralReviewInputs = new Vector2(Mathf.Clamp(-sample.Bank * .055f, -.55f, .55f), 0f);
                yield return null;
                failure = SampleManeuver(fixture, out sample);
            }
            lateralReviewInputs = Vector2.zero;
            if (failure == null && Mathf.Abs(sample.Bank) > 14f) failure = "roll did not return to shallow bank for the yaw trial";
            if (failure == null) yield return MeasureNativeManeuver(fixture, false, (passed, peak) => { yawPassed = passed; yawPeak = peak; });
            else Record("maneuver_yaw", "FAIL: " + failure);

            // Recorded by the first v26 stock-response run, same full-fuel + central-bay loadout and command pulses.
            const float baselineMass = 91109f, baselineRoll = 7.29f, baselineYaw = 3.32f;
            float mass = fixture != null ? fixture.GetMass() : 0f;
            float rollScale = FortressFlightControls.RollResponseMultiplier, yawScale = FortressFlightControls.YawResponseMultiplier;
            bool defaultSettings = Mathf.Approximately(rollScale, FortressFlightControls.DefaultRollResponseMultiplier) &&
                Mathf.Approximately(yawScale, FortressFlightControls.DefaultYawResponseMultiplier);
            bool comparable = heavyReview && Mathf.Abs(mass - baselineMass) <= 750f && defaultSettings;
            float rollGain = rollPeak / baselineRoll, yawGain = yawPeak / baselineYaw;
            bool verifiedGain = rollGain >= 1.30f && rollGain <= 1.65f && yawGain >= 1.30f && yawGain <= 1.90f;
            string gainStatus = !rollPassed || !yawPassed ? "FAIL" : !comparable ? "MEASURED_DIFFERENT_MASS_OR_CONFIG" :
                verifiedGain ? "PASS_FASTER_MATCHED_V26_RESPONSE" : "FAIL_DEFAULT_RESPONSE_GAIN";
            Record("maneuver_response_comparison", $"{gainStatus};baseline_mass_kg={baselineMass:F0};mass_kg={mass:F0};" +
                $"roll_response_scale={rollScale:F2};yaw_response_scale={yawScale:F2};" +
                $"roll_peak_deg_s={rollPeak:F2};baseline_roll_peak_deg_s={baselineRoll:F2};roll_change_pct={(rollGain - 1f) * 100f:F1};" +
                $"yaw_peak_deg_s={yawPeak:F2};baseline_yaw_peak_deg_s={baselineYaw:F2};yaw_change_pct={(yawGain - 1f) * 100f:F1}");

            bool sustainedRoll = false, sustainedYaw = false;
            if (rollPassed && yawPassed)
            {
                yield return MeasureSustainedReversal(fixture, true, passed => sustainedRoll = passed);
                yield return MeasureSustainedReversal(fixture, false, passed => sustainedYaw = passed);
            }
            bool allPassed = rollPassed && yawPassed && sustainedRoll && sustainedYaw && (!comparable || verifiedGain);
            Record("maneuver_stability", allPassed ? "PASS_NATIVE_ROLL_AND_YAW_RECOVERY" :
                "FAIL: see native pulse, response comparison and sustained reversal entries");
            complete(allPassed);
        }
    }
}
