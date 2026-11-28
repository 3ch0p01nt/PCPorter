using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace PCPorter.Migration.Items;

/// <summary>How items write their payloads (item_payloads.json, apps\*.json): camelCase, indented, enums as kebab-case words, no nulls.</summary>
public static class ItemJson
{
    public static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,          // payloads are data files, never put into HTML as they are
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.KebabCaseLower) },
        MaxDepth = 32,
    };

    public static string Write<T>(T value) => JsonSerializer.Serialize(value, Options).Replace("\r\n", "\n");

    /// <exception cref="JsonException">Not a payload of this shape.</exception>
    public static T Read<T>(string json) => JsonSerializer.Deserialize<T>(json, Options) ?? throw new JsonException("The payload is empty.");
}
