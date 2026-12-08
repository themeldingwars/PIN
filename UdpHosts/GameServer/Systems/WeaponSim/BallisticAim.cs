using System;
using System.Numerics;

namespace GameServer.Systems.WeaponSim;

public static class BallisticAim
{
    public static bool TrySolve(Vector3 origin, Vector3 target, float speed, float gravity, out Vector3 aim)
    {
        aim = Vector3.Zero;
        if (speed <= 0f || gravity <= 0f)
        {
            return false;
        }

        var delta = target - origin;
        double dx = delta.X;
        double dy = delta.Y;
        double dz = delta.Z;
        double horizontal = Math.Sqrt((dx * dx) + (dy * dy));
        double v = speed;
        double g = gravity;

        if (horizontal < 0.01)
        {
            aim = dz >= 0f ? Vector3.UnitZ : -Vector3.UnitZ;
            return true;
        }

        double dirX = dx / horizontal;
        double dirY = dy / horizontal;

        // Solve z = x*tan(theta) - g*x^2/(2*v^2*cos^2(theta)) for tan(theta), using the low arc.
        double a = (g * horizontal * horizontal) / (2.0 * v * v);
        double c = dz + a;
        double discriminant = (horizontal * horizontal) - (4.0 * a * c);

        double tan;
        if (discriminant < 0.0)
        {
            // Out of reach for this speed/gravity pair: aim at the maximum-range angle toward the target instead of
            // firing flat into the ground.
            tan = (v * v) / (g * horizontal);
        }
        else
        {
            double sqrt = Math.Sqrt(discriminant);
            double denominator = horizontal + sqrt;
            tan = denominator > 1e-6 ? (2.0 * c) / denominator : (horizontal - sqrt) / (2.0 * a);
        }

        if (double.IsNaN(tan) || double.IsInfinity(tan))
        {
            return false;
        }

        aim = Vector3.Normalize(new Vector3((float)dirX, (float)dirY, (float)tan));
        return true;
    }
}
