using BepInEx.Configuration;
using HarmonyLib;
using UnityEngine;

namespace DFB.Fortress
{
    internal static class FortressFlightControls
    {
        internal const float DefaultRollResponseMultiplier = 1.45f;
        internal const float DefaultYawResponseMultiplier = 1.90f;
        private const float FullAuthorityResponseMultiplier = 1.45f;
        private const float BaselineRollRate = .42f;
        private const float BaselineYawRate = .20f;
        private const float BaselineRollAuthority = .52f;
        private const float BaselineYawAuthority = .40f;
        private const float MaximumRollAuthority = .66f;
        private const float MaximumYawAuthority = .59f;
        private static ConfigEntry<float> rollResponse, yawResponse;
        internal static float RollResponseMultiplier => rollResponse?.Value ?? DefaultRollResponseMultiplier;
        internal static float YawResponseMultiplier => yawResponse?.Value ?? DefaultYawResponseMultiplier;
        private static float usableCanardIncidence = 16.5f;

        private struct FilterState
        {
            internal bool Active;
            internal Vector2 RawLateral;
            internal float AirborneBlend, EquivalentSpeed;
            internal FortressFlightEnvelope Envelope;
        }

        internal static void BindSettings(ConfigFile config)
        {
            rollResponse = config.Bind("Fortress Flight", "RollResponseMultiplier", DefaultRollResponseMultiplier,
                new ConfigDescription("Fortress pilot-commanded roll rate relative to the v26 baseline. Full effect outside departure protection from 74 m/s equivalent airspeed.",
                    new AcceptableValueRange<float>(.65f, 1.65f)));
            yawResponse = config.Bind("Fortress Flight", "YawResponseMultiplier", DefaultYawResponseMultiplier,
                new ConfigDescription("Fortress pilot-commanded yaw rate relative to the v26 baseline. Full effect outside departure protection from 74 m/s equivalent airspeed.",
                    new AcceptableValueRange<float>(.65f, 2f)));
            if (Mathf.Approximately(yawResponse.Value, 1.58f) || Mathf.Approximately(yawResponse.Value, 1.76f))
                yawResponse.Value = DefaultYawResponseMultiplier;
        }

        internal static void Install(Harmony harmony)
        {
            FortressThrottle.Install(harmony);
            harmony.Patch(AccessTools.Method(typeof(Aircraft), nameof(Aircraft.FilterInputs)),
                prefix: new HarmonyMethod(typeof(FortressFlightControls), nameof(PrepareNativeInputs)),
                postfix: new HarmonyMethod(typeof(FortressFlightControls), nameof(StabilizeNativeInputs)));
        }

        private static float AirborneBlend(Aircraft aircraft) => Mathf.InverseLerp(1f, 5f, aircraft.radarAlt);

        private static void PrepareNativeInputs(Aircraft __instance, out FilterState __state)
        {
            __state = default;
            if (AircraftRegistry.Definition == null || ((Unit)__instance).definition != AircraftRegistry.Definition ||
                __instance.disabled || !__instance.LocalSim)
                return;

            // Allow the stock nosewheel and takeoff-rotation filter to lead near the ground.
            float airborneBlend = AirborneBlend(__instance);
            var body = __instance.CockpitRB();
            var inputs = __instance.GetInputs();
            if (airborneBlend <= 0f || body == null || body.isKinematic || inputs == null) return;

            Vector3 rates = body.transform.InverseTransformDirection(body.angularVelocity);
            Vector3 flow = body.transform.InverseTransformDirection(body.velocity - __instance.GetWindVelocity());
            float speed = flow.magnitude;
            if (speed <= .1f || !float.IsFinite(speed) || !float.IsFinite(rates.sqrMagnitude) ||
                !float.IsFinite(__instance.airDensity) || !float.IsFinite(__instance.gForce)) return;

            float equivalentSpeed = speed * Mathf.Sqrt(Mathf.Max(.03f, __instance.airDensity) / 1.225f);
            float alpha = Mathf.Atan2(-flow.y, flow.z) * Mathf.Rad2Deg;
            float beta = Mathf.Atan2(flow.x, Mathf.Sqrt(flow.y * flow.y + flow.z * flow.z)) * Mathf.Rad2Deg;
            var envelope = new FortressFlightEnvelope(alpha, beta, equivalentSpeed, flow.z / speed, __instance.gForce,
                rates.x, rates.z, rates.y);
            __state = new FilterState
            {
                Active = true,
                RawLateral = new Vector2(inputs.roll, inputs.yaw),
                AirborneBlend = airborneBlend,
                EquivalentSpeed = equivalentSpeed,
                Envelope = envelope
            };
            // Reduce a hazardous demand before the stock PID integrates it.
            inputs.pitch = Mathf.Lerp(inputs.pitch, envelope.LimitPitchDemand(inputs.pitch), airborneBlend);
        }

        private static void StabilizeNativeInputs(Aircraft __instance, FilterState __state)
        {
            if (!__state.Active) return;
            float responseBlend = Mathf.InverseLerp(48f, 74f, __state.EquivalentSpeed);
            float rollResponseScale = Mathf.Lerp(1f, RollResponseMultiplier, responseBlend);
            float yawResponseScale = Mathf.Lerp(1f, YawResponseMultiplier, responseBlend);
            float rollLimit = Mathf.Lerp(BaselineRollAuthority, MaximumRollAuthority, Mathf.InverseLerp(1f, FullAuthorityResponseMultiplier, rollResponseScale));
            float yawAuthority = Mathf.InverseLerp(1f, FullAuthorityResponseMultiplier, YawResponseMultiplier);
            float yawLimit = Mathf.Lerp(BaselineYawAuthority, MaximumYawAuthority, yawAuthority * responseBlend);

            var lateral = __state.Envelope.StabilizeLateral(__state.RawLateral.x, __state.RawLateral.y,
                BaselineRollRate * rollResponseScale, BaselineYawRate * yawResponseScale, rollLimit, yawLimit);
            var inputs = __instance.GetInputs();
            inputs.pitch = Mathf.Lerp(inputs.pitch, __state.Envelope.LimitNativePitchOutput(inputs.pitch), __state.AirborneBlend);
            inputs.roll = Mathf.Lerp(inputs.roll, lateral.Roll, __state.AirborneBlend);
            inputs.yaw = Mathf.Lerp(inputs.yaw, lateral.Yaw, __state.AirborneBlend);
        }

        internal static void ConfigureCanardPolar(Airfoil foil)
        {
            // Match the game's 128-place half-turn table instead of selecting the later post-stall lobe.
            const float tableStep = 2.8125f;
            float peak = 17f;
            usableCanardIncidence = 16.5f;
            if (foil?.liftCoef != null)
            {
                float neutralLift = foil.liftCoef.Evaluate(0f);
                float preceding = 0f;
                for (float angle = tableStep; angle <= 45f; angle += tableStep)
                {
                    float positive = Mathf.Abs(foil.liftCoef.Evaluate(angle * Mathf.Deg2Rad) - neutralLift);
                    float negative = Mathf.Abs(foil.liftCoef.Evaluate(-angle * Mathf.Deg2Rad) - neutralLift);
                    float current = Mathf.Min(positive, negative);
                    if (angle >= 10f && current < preceding - .02f)
                    {
                        peak = angle - tableStep;
                        usableCanardIncidence = Mathf.Clamp(peak - .35f, 12f, 18f);
                        break;
                    }
                    preceding = current;
                }
            }
            Plugin.Log.LogInfo($"Fortress departure protection: donor_canard_polar={foil?.name ?? "native fallback"};" +
                $"first_lift_peak_sample_deg={peak:F2};protected_canard_incidence_deg={usableCanardIncidence:F2};" +
                $"airborne_alpha_guard_deg=11..21;beta_guard_deg=7..23;load_guard_g=6.5..{FortressFlightEnvelope.LoadLimitG:F1};" +
                "high_q_pitch_authority=True;mechanical_canard_deg=45.");
        }

        internal static float LimitCanard(Aircraft aircraft, AeroPart nativePart, Transform pivot, ModelAsset.Node node, float request)
        {
            float airborne = AirborneBlend(aircraft);
            var body = nativePart != null ? nativePart.rb : null;
            if (airborne <= 0f || body == null || pivot.parent == null) return request;

            Quaternion neutral = pivot.parent.rotation * node.Rotation;
            var flow = Quaternion.Inverse(neutral) * (body.velocity - aircraft.GetWindVelocity());
            float speed = flow.magnitude;
            if (speed <= .1f || !float.IsFinite(speed)) return request;

            float incidence = Mathf.Atan2(-flow.y, flow.z) * Mathf.Rad2Deg;
            float limited = FortressFlightEnvelope.LimitCanardAngle(request, incidence, node.Axis.x,
                Mathf.Abs(node.Parameter), usableCanardIncidence, flow.z / speed);
            return Mathf.Lerp(request, limited, airborne);
        }
    }
}
