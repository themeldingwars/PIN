using System.Numerics;

namespace Shared.Content.Chat;

/// <summary>How far the local chat channels carry, in meters.</summary>
public static class ChatRange
{
    public const float Say = 50f;
    public const float Yell = 150f;

    /// <summary>A listener exactly at the range still hears the line.</summary>
    public static bool Hears(float range, Vector3 speaker, Vector3 listener) => Vector3.DistanceSquared(speaker, listener) <= range * range;
}
