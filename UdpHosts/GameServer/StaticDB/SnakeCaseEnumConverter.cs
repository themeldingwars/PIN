using System;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace GameServer.StaticDB;

public class SnakeCaseEnumConverter<T> : JsonStringEnumConverter<T>
    where T : struct, Enum
{
    public SnakeCaseEnumConverter()
        : base(JsonNamingPolicy.SnakeCaseLower)
    {
    }
}
