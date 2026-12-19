namespace Shared.Collision.Navigation;

public static class NavStamp
{
    public const long Start = unchecked((long)0xcbf29ce484222325);

    public static long Mix(long stamp, long value)
    {
        unchecked
        {
            for (int i = 0; i < 8; i++)
            {
                stamp ^= (value >> (i * 8)) & 0xff;
                stamp *= 0x100000001b3;
            }

            return stamp;
        }
    }

    public static long Mix(long stamp, float value)
    {
        return Mix(stamp, (long)BitConverter.SingleToInt32Bits(value));
    }

    public static long Mix(long stamp, string value)
    {
        foreach (var c in value)
        {
            stamp = Mix(stamp, (long)c);
        }

        return stamp;
    }
}
