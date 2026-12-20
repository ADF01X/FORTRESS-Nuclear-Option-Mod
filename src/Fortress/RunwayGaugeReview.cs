using System;
using System.Linq;
using HarmonyLib;
using UnityEngine;

namespace DFB.Fortress
{
    public sealed partial class RunwayProbe
    {
        private sealed class GaugeSample
        {
            internal readonly float[] Native = new float[5];
            internal readonly float[] Angles = new float[5];
            internal float MaximumError;
        }

        private static GaugeSample CaptureFlightNeedles(Aircraft fixture)
        {
            var gauges = fixture == null ? null : fixture.GetComponent<FortressRoundGauges>();
            var body = fixture?.CockpitRB();
            if (gauges == null || body == null) return null;
            var part = AccessTools.Field(typeof(Turbofan), "part");
            var engines = fixture.engineStates.OfType<Turbofan>().ToArray();
            var ordered = new[] { "engine_L", "engine_R" }.Select(name => engines.SingleOrDefault(engine =>
                part.GetValue(engine) is UnitPart attached && attached.parentUnit == fixture && attached.name == name)).ToArray();
            if (ordered.Any(engine => engine == null || engine.GetMaxRPM() <= 0f)) return null;
            var sample = new GaugeSample();
            sample.Native[0] = Vector3.Distance(body.velocity, fixture.GetWindVelocity()) * 3.6f;
            sample.Native[1] = fixture.transform.GlobalPosition().y / 1000f;
            sample.Native[2] = body.velocity.y;
            sample.Native[3] = 100f * ordered[0].GetRPM() / ordered[0].GetMaxRPM();
            sample.Native[4] = 100f * ordered[1].GetRPM() / ordered[1].GetMaxRPM();
            for (int index = 0; index < sample.Angles.Length; index++)
            {
                if (!gauges.TryMeasure(index, sample.Native[index], out sample.Angles[index], out float error)) return null;
                sample.MaximumError = Mathf.Max(sample.MaximumError, error);
            }
            return sample;
        }

        private bool VerifyFlightNeedles(GaugeSample takeoff, GaugeSample airborne)
        {
            var distances = new float[5];
            bool valid = takeoff != null && airborne != null;
            if (valid)
                for (int i = 0; i < distances.Length; i++)
                    distances[i] = Mathf.Abs(airborne.Angles[i] - takeoff.Angles[i]);
            bool passed = valid && takeoff.MaximumError < .25f && airborne.MaximumError < .25f &&
                distances[0] > 7f && distances[1] > .10f && distances[2] > 3f && distances[3] > 5f && distances[4] > 5f;
            string Join(float[] data) => data == null ? "" : string.Join(",", data.Select(value => value.ToString("F3")));
            Record("native_round_gauges", $"{(passed ? "PASS_FIVE_FLIGHT_NEEDLES_FOLLOW_NATIVE_DATA" : "FAIL")};" +
                $"sources=TAS,MSL,vertical_speed,RPM_L_pct,RPM_R_pct;start_native={Join(takeoff?.Native)};" +
                $"lift_native={Join(airborne?.Native)};measured_sweeps_deg={Join(distances)};" +
                $"start_angle_error_deg={takeoff?.MaximumError:F3};lift_angle_error_deg={airborne?.MaximumError:F3}");
            return passed;
        }

        private static (float Charge, float Angle, float Error) SampleCapacitorNeedle(Aircraft fixture)
        {
            var gauges = fixture?.GetComponent<FortressRoundGauges>();
            var power = fixture?.GetPowerSupply();
            float charge = power == null ? float.NaN : power.GetCharge() * 100f;
            if (gauges != null && gauges.TryMeasure(5, charge, out float angle, out float error))
                return (charge, angle, error);
            return (float.NaN, float.NaN, float.PositiveInfinity);
        }

        private bool VerifyCapacitorNeedle((float Charge, float Angle, float Error) full,
            (float Charge, float Angle, float Error) discharging)
        {
            bool passed = full.Error < .15f && discharging.Error < .15f &&
                full.Charge - discharging.Charge > .1f && full.Angle - discharging.Angle > .27f;
            Record("native_capacitor_gauge", $"{(passed ? "PASS_CAPACITOR_NEEDLE_FOLLOWS_NATIVE_ECM_DRAW" : "FAIL")};" +
                $"native_full_pct={full.Charge:F3};native_ecm_pct={discharging.Charge:F3};" +
                $"full_angle_deg={full.Angle:F3};ecm_angle_deg={discharging.Angle:F3};" +
                $"full_error_deg={full.Error:F3};ecm_error_deg={discharging.Error:F3}");
            return passed;
        }
    }
}
