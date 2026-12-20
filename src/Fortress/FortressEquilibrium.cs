using System;

namespace DFB.Fortress
{
    internal static class FortressEquilibrium
    {
        // Find the first reachable stable crossing; null/NaN denotes unavailable trim.
        // This search never changes a velocity or applies a force to the aircraft.
        internal static bool TrySolve(Func<double, double?> excessThrust, double minimum, double maximum,
            double increment, out double speed, out double residual)
        {
            speed = residual = double.NaN;
            double previousSpeed = minimum;
            double? previous = excessThrust(minimum);
            for (double currentSpeed = minimum + increment; currentSpeed <= maximum; currentSpeed += increment)
            {
                double? current = excessThrust(currentSpeed);
                if (previous.HasValue && current.HasValue && previous.Value > 0 && current.Value <= 0)
                {
                    double low = previousSpeed, high = currentSpeed;
                    for (int iteration = 0; iteration < 32 && high - low > .005; iteration++)
                    {
                        double middle = .5 * (low + high);
                        double? force = excessThrust(middle);
                        if (!force.HasValue || !double.IsFinite(force.Value)) return false;
                        if (force.Value > 0) low = middle;
                        else high = middle;
                    }
                    speed = .5 * (low + high);
                    residual = excessThrust(speed) ?? double.NaN;
                    return double.IsFinite(residual);
                }
                previous = current;
                previousSpeed = currentSpeed;
            }
            return false;
        }
    }
}
