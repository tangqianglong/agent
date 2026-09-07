using System.Text.Json;
using System.Text.Json.Serialization;

namespace CodingAgent.EventRetention;

internal static class EventRetentionJson
{
    public static JsonSerializerOptions CreatePersistenceOptions() => new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() }
    };
}
