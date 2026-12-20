using System;

namespace DFB.Fortress
{
    // The simulator still calculates lift, drag, structural loads and stalls.
    // This law limits commands that deepen an existing departure.
    internal readonly struct FortressFlightEnvelope
    {
        internal const float LoadLimitG = 8f;
        private const float DegreesPerRadian = 57.29578f;
        private const float LoadGuardStartG = 6.5f;
        private readonly float alpha, predictedAlpha, beta, equivalentSpeed, pitchRate, rollRate, yawRate;
        private readonly float alphaRisk, slipRisk, rollRisk, yawRisk, lowSpeedRisk, loadRisk, forwardFlow, pitchAuthority;

        internal FortressFlightEnvelope(float alpha, float beta, float equivalentSpeed, float forwardFraction,
            float normalLoad, float pitchRate, float rollRate, float yawRate)
        {
            this.alpha = alpha;
            this.beta = beta;
            this.equivalentSpeed = equivalentSpeed;
            this.pitchRate = pitchRate;
            this.rollRate = rollRate;
            this.yawRate = yawRate;
            // Positive input and positive body X rate both lower the nose.
            predictedAlpha = alpha - Math.Clamp(pitchRate * DegreesPerRadian * .20f, -9f, 9f);
            alphaRisk = Smooth(11f, 21f, MathF.Max(MathF.Abs(alpha), MathF.Abs(predictedAlpha)));
            slipRisk = Smooth(7f, 23f, MathF.Abs(beta));
            rollRisk = Smooth(33f, 65f, MathF.Abs(rollRate) * DegreesPerRadian);
            yawRisk = Smooth(17f, 40f, MathF.Abs(yawRate) * DegreesPerRadian);
            lowSpeedRisk = 1f - Smooth(41f, 65f, equivalentSpeed);
            loadRisk = Smooth(LoadGuardStartG, LoadLimitG, MathF.Abs(normalLoad));
            // Prevent a full low-speed pitch command becoming a destructive high-q
            // pull-up before the measured load-factor feedback has time to respond.
            pitchAuthority = Math.Clamp(180f * 180f / MathF.Max(equivalentSpeed * equivalentSpeed, 1f), .12f, 1f);
            // Aerodynamic feedback cannot assume normal control signs in reversed flow.
            forwardFlow = Smooth(.05f, .63f, forwardFraction);
        }

        private static float Smooth(float lo, float hi, float value)
        {
            float t = Math.Clamp((value - lo) / (hi - lo), 0f, 1f);
            return t * t * (3f - 2f * t);
        }

        internal float LimitPitchDemand(float pitch)
        {
            pitch = Math.Clamp(pitch, -1f, 1f);
            float direction = MathF.Abs(alpha) > 2f ? MathF.Sign(alpha) : predictedAlpha < -2f ? -1f : 1f;
            float loadDirection = MathF.Abs(alpha) > 2f ? direction : 1f;
            float stallDemand = MathF.Max(alphaRisk, MathF.Max(.74f * lowSpeedRisk, .64f * slipRisk));
            float adverse = pitch * direction < 0f ? stallDemand : 0f;
            float loadAuthority = pitch * loadDirection < 0f ? 1f - loadRisk : 1f;
            return pitch * loadAuthority * (1f - .88f * adverse) * (.28f + .72f * forwardFlow) * pitchAuthority;
        }

        internal float LimitNativePitchOutput(float nativePitch)
        {
            // Demand was already scheduled before the native PID. Limit its
            // output rather than multiplying by the pressure schedule again.
            float ceiling = pitchAuthority;
            float loadDirection = alpha < -2f ? -1f : 1f;
            if (nativePitch * loadDirection < 0f) ceiling *= 1f - loadRisk;
            float limited = Math.Clamp(nativePitch, -ceiling, ceiling);
            if (MathF.Abs(alpha) <= 11f) return limited;

            float sign = MathF.Sign(alpha);
            float excess = MathF.Max(0f, sign * predictedAlpha - 11f);
            float recovery = Math.Clamp(excess * .029f - sign * pitchRate * .26f, 0f, .42f);
            float signed = sign * limited;
            float output = sign * (signed + (MathF.Max(signed, recovery * pitchAuthority) - signed) * alphaRisk * forwardFlow);
            return Math.Clamp(output, -pitchAuthority, pitchAuthority);
        }

        internal (float Roll, float Yaw) StabilizeLateral(float rawRoll, float rawYaw,
            float rollRateCommand, float yawRateCommand, float rollLimit, float yawLimit)
        {
            rawRoll = Math.Clamp(rawRoll, -1f, 1f);
            rawYaw = Math.Clamp(rawYaw, -1f, 1f);
            float departure = MathF.Max(alphaRisk, MathF.Max(slipRisk, rollRisk));
            float coupled = MathF.Abs(rawRoll * rawYaw) * MathF.Max(departure, lowSpeedRisk);
            float rollDemand = rawRoll * rollRateCommand * (1f - .84f * departure) *
                (1f - .45f * lowSpeedRisk) * (1f - .25f * loadRisk) * (1f - .32f * coupled);
            float yawDemand = rawYaw * yawRateCommand * (1f - .72f * MathF.Max(alphaRisk, yawRisk)) *
                (1f - .36f * lowSpeedRisk) * (1f - .25f * loadRisk);
            if (rawYaw * beta < 0f) yawDemand *= 1f - .90f * slipRisk;

            float slipCorrection = Math.Clamp(beta / DegreesPerRadian, -.40f, .40f) * (1.18f + .72f * slipRisk);
            float roll = Math.Clamp((1.24f + .55f * departure) * (rollRate + rollDemand), -rollLimit, rollLimit);
            float yaw = Math.Clamp((1.56f + .63f * yawRisk) * (yawDemand - yawRate) + slipCorrection, -yawLimit, yawLimit);
            float pressureScale = MathF.Max(1f, equivalentSpeed / 90f);
            float authority = MathF.Max(.30f, 1f / (pressureScale * pressureScale));
            return (authority * (forwardFlow * roll + (1f - forwardFlow) * .13f * rawRoll),
                    authority * (forwardFlow * yaw + (1f - forwardFlow) * .11f * rawYaw));
        }

        internal static float LimitCanardAngle(float request, float neutralIncidence, float axisDirection,
            float mechanismLimit, float usableIncidence, float forwardFraction)
        {
            if (MathF.Abs(axisDirection) < .95f) return request;
            float targetIncidence = neutralIncidence - request * axisDirection;
            float protectedIncidence = Math.Clamp(targetIncidence, -usableIncidence, usableIncidence);
            float limited = Math.Clamp((neutralIncidence - protectedIncidence) / axisDirection, -mechanismLimit, mechanismLimit);
            float flow = Smooth(.05f, .63f, forwardFraction);
            return limited * flow + (.25f * request) * (1f - flow);
        }
    }
}
