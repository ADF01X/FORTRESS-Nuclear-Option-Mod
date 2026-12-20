using System;
using System.Collections;
using UnityEngine;

namespace DFB.Fortress
{
    public sealed partial class RunwayProbe
    {
        private IEnumerator VerifyNativeMachLimit(Action<bool> report)
        {
            // A numerical estimate is metadata only; native flight integration determines actual speed.
            bool passed = FortressPerformance.Available &&
                float.IsFinite(FortressPerformance.ForceResidualN) && Mathf.Abs(FortressPerformance.ForceResidualN) < 1000f &&
                Mathf.Abs(AircraftRegistry.Definition.aircraftInfo.maxSpeed - FortressPerformance.SeaLevelEstimateKilometersPerHour) < .05f;
            Record("native_speed_equilibrium", $"{(passed ? "PASS_NUMERICAL_ESTIMATE_ONLY" : "FAIL")};" +
                $"reference_altitude_m={FortressPerformance.ReferenceAltitudeM};reference_mass_kg={FortressPerformance.ReferenceMassKg};" +
                $"estimated_km_h={FortressPerformance.SeaLevelEstimateKilometersPerHour:F2};estimated_mach={FortressPerformance.EstimatedMach:F3};" +
                $"force_residual_n={FortressPerformance.ForceResidualN:F2};hard_cap=False;added_braking_force=False;" +
                "actual_full_power_cruise_not_tested=True");
            report(passed);
            yield break;
        }
    }
}
