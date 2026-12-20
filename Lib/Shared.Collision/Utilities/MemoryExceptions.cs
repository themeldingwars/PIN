namespace Shared.Collision.Utilities;

public static class MemoryExceptions
{
    public static bool IsOutOfMemory(Exception e)
    {
        return e switch
        {
            OutOfMemoryException => true,
            AggregateException aggregate => aggregate.Flatten().InnerExceptions.Any(IsOutOfMemory),
            _ => e.InnerException != null && IsOutOfMemory(e.InnerException),
        };
    }
}
