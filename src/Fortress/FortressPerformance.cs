using System;
using System.Linq;
using HarmonyLib;
using UnityEngine;

namespace DFB.Fortress
{
    // Read-only steady level-flight estimate using the installed native model. The
    // actual aircraft is integrated exclusively by the game's existing physics.
    internal static class FortressPerformance
    {
        internal const float ReferenceAltitudeM = 0f;
        internal const float ReferenceMassKg = NativeFlightBaseline.MaxTakeoffMassKg;
        internal static bool Available { get; private set; }
        internal static float SeaLevelEstimateKilometersPerHour { get; private set; }
        internal static float EstimatedMach => SeaLevelEstimateKilometersPerHour / (3.6f * LevelInfo.GetSpeedOfSound(ReferenceAltitudeM));
        internal static float ForceResidualN { get; private set; }
        internal static float TrimDegrees { get; private set; }
        private static bool completedWithNativeAssets;
        private static int readyAttempts;
        private const float ChartStep = .04908734f;

        private sealed class Surface
        {
            internal Quaternion Rotation;
            internal Vector3 Right, OtherForward;
            internal float Area, DragArea, Channeling;
            internal Airfoil Foil;
        }

        internal static void Configure(Aircraft aircraft)
        {
            Available = false;
            SeaLevelEstimateKilometersPerHour = ((AircraftDefinition)aircraft.definition).aircraftInfo.maxSpeed;
            try { ConfigureEstimate(aircraft); }
            catch (Exception error)
            {
                Plugin.Log.LogWarning("Fortress performance estimate unavailable; native flight remains unrestricted. " + error);
            }
        }

        internal static void RefreshWhenReady()
        {
            if (completedWithNativeAssets || readyAttempts >= 2 || AircraftRegistry.Definition?.unitPrefab == null || GameAssets.i == null) return;
            readyAttempts++;
            Configure(AircraftRegistry.Definition.unitPrefab.GetComponent<Aircraft>());
        }

        private static void ConfigureEstimate(Aircraft aircraft)
        {
            var definition = (AircraftDefinition)aircraft.definition;
            var foils = definition.aircraftParameters.airfoils;
            var foilIndex = AccessTools.Field(typeof(AeroPart), "airfoil");
            var inverse = Quaternion.Inverse(aircraft.transform.rotation);
            var surfaces = aircraft.GetComponentsInChildren<AeroPart>(true).Select(part =>
            {
                var transform = part.LiftNormal != null ? part.LiftNormal : part.transform;
                int index = (int)foilIndex.GetValue(part);
                return new Surface
                {
                    Rotation = inverse * transform.rotation,
                    Right = inverse * transform.right,
                    OtherForward = inverse * part.transform.forward,
                    Channeling = (float)AccessTools.Field(typeof(AeroPart), "airflowChanneling").GetValue(part),
                    Area = part.WingArea, DragArea = part.dragArea,
                    Foil = index >= 0 && index < foils.Length ? foils[index] : null
                };
            }).ToArray();
            var engines = aircraft.GetComponentsInChildren<Turbofan>(true);
            var altitudeField = AccessTools.Field(typeof(Turbofan), "altitudeThrust");
            var speedField = AccessTools.Field(typeof(Turbofan), "speedThrust");
            var thrust = engines.Select(engine => (engine.staticThrust,
                altitude: (AnimationCurve)altitudeField.GetValue(engine),
                speed: (AnimationCurve)speedField.GetValue(engine))).ToArray();
            var assets = GameAssets.i;
            if (assets?.airDensityAltitude == null)
                throw new InvalidOperationException("Native atmospheric assets are not ready; estimate will run after preload.");
            float density = assets.airDensityAltitude.Evaluate(ReferenceAltitudeM * .001f);
            float sound = LevelInfo.GetSpeedOfSound(ReferenceAltitudeM);
            float weight = ReferenceMassKg * Physics.gravity.magnitude;

            Vector3 AerodynamicForce(float speed, float alpha)
            {
                var direction = new Vector3(0f, -Mathf.Sin(alpha), Mathf.Cos(alpha));
                float q = .5f * density * speed * speed;
                float mach = speed / sound;
                float wave = 1f;
                if (mach > .8f && mach < 1.2f)
                {
                    float peak = 1f - Mathf.Min(Mathf.Abs(1f - mach), .2f) / .2f;
                    wave += .15f * peak * peak * peak;
                }
                Vector3 force = Vector3.zero;
                foreach (var surface in surfaces)
                {
                    var flow = surface.Channeling > 0f ? Vector3.RotateTowards(direction, surface.OtherForward, surface.Channeling, 0f) : direction;
                    var local = Quaternion.Inverse(surface.Rotation) * flow;
                    float angle = Mathf.Atan2(local.y, local.z);
                    float lift = surface.Foil == null ? 1.8f * Mathf.Sin(5f * angle) : Sample(surface.Foil.liftCoef, angle);
                    float drag = surface.Foil == null ? 1.5f * (1f - Mathf.Cos(2f * angle)) + .02f : Sample(surface.Foil.dragCoef, angle);
                    force -= Vector3.Cross(flow, surface.Right).normalized * (lift * q * surface.Area);
                    force -= flow * ((drag * surface.Area + .5f * surface.DragArea) * q * wave);
                }
                return force;
            }

            float lastTrim = float.NaN;
            double? Excess(double velocity)
            {
                float speed = (float)velocity;
                float installed = thrust.Sum(engine => engine.staticThrust * engine.altitude.Evaluate(ReferenceAltitudeM) * engine.speed.Evaluate(speed));
                float Balance(float alpha)
                {
                    var liftAxis = new Vector3(0f, Mathf.Cos(alpha), Mathf.Sin(alpha));
                    return Vector3.Dot(AerodynamicForce(speed, alpha), liftAxis) + installed * Mathf.Sin(alpha) - weight;
                }
                float low = -10f * Mathf.Deg2Rad, high = 16f * Mathf.Deg2Rad;
                if (Balance(low) > 0f || Balance(high) < 0f) return null;
                for (int i = 0; i < 24; i++)
                {
                    float middle = .5f * (low + high);
                    if (Balance(middle) < 0f) low = middle;
                    else high = middle;
                }
                float alpha = .5f * (low + high);
                lastTrim = alpha * Mathf.Rad2Deg;
                var direction = new Vector3(0f, -Mathf.Sin(alpha), Mathf.Cos(alpha));
                return installed * Mathf.Cos(alpha) + Vector3.Dot(AerodynamicForce(speed, alpha), direction);
            }

            Available = FortressEquilibrium.TrySolve(Excess, 40, 1200, 5, out double solution, out double residual);
            completedWithNativeAssets = true;
            SeaLevelEstimateKilometersPerHour = Available ? (float)solution * 3.6f : definition.aircraftInfo.maxSpeed;
            ForceResidualN = (float)residual;
            TrimDegrees = lastTrim;
            definition.aircraftInfo.maxSpeed = SeaLevelEstimateKilometersPerHour;
            Plugin.Log.LogInfo($"Fortress numerical level-flight estimate: solved={Available};reference_altitude_m={ReferenceAltitudeM:F0};" +
                $"reference_mass_kg={ReferenceMassKg:F0};clean=True;gear_up=True;full_throttle=True;neutral_controls=True;pitch_moment_trim_not_solved=True;" +
                $"speed_km_h={SeaLevelEstimateKilometersPerHour:F1};mach={EstimatedMach:F3};alpha_deg={TrimDegrees:F3};residual_n={ForceResidualN:F2};" +
                "native_128_sample_polars=True;native_thrust_curves=True;velocity_cap=False;added_braking_force=False;" +
                "scope=steady_force_balance_estimate_not_CFD_or_measured_top_speed");
        }

        private static float Sample(AnimationCurve curve, float angle)
        {
            float index = Mathf.Clamp(angle * 20.37185f + 64f, 0f, 127f);
            int lower = Mathf.FloorToInt(index), upper = Mathf.Min(lower + 1, 127);
            return Mathf.Lerp(curve.Evaluate((lower - 64) * ChartStep), curve.Evaluate((upper - 64) * ChartStep), index - lower);
        }
    }
}
