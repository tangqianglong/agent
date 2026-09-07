using System.Text.Json;
using System.Text.Json.Serialization;

namespace CodingAgent.EventArchive;

internal static class EventArchiveJson
{
    public static JsonSerializerOptions CreatePersistenceOptions(bool indented = false) =>
        new(JsonSerializerDefaults.Web)
        {
            WriteIndented = indented,
            AllowDuplicateProperties = false,
            PropertyNameCaseInsensitive = false,
            RespectNullableAnnotations = true,
            RespectRequiredConstructorParameters = true,
            UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
            Converters = { new JsonStringEnumConverter(allowIntegerValues: false) }
        };
}
