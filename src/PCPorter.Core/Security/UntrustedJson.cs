using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;

namespace PCPorter.Core.Security;

/// <summary>
/// Reading JSON from another PC (a backup's payloads, a rule file, the move wizard's memory) into records that trust
/// their fields. RespectNullableAnnotations refuses an explicit null for a non-nullable property, but not a missing
/// constructor field (the record then gets null all the same) nor a null list entry ("[null]"). With these two each is
/// a <see cref="JsonException"/>, like any other wrong shape; writing is unchanged.
/// </summary>
public static class UntrustedJson
{
    /// <summary>Refuses a null entry in a list of objects or strings (T[], List&lt;T&gt;, IReadOnlyList&lt;T&gt; and the other list interfaces).</summary>
    public static readonly JsonConverterFactory NoNullElements = new NoNullElementsFactory();

    /// <summary>
    /// A type-info modifier: a constructor field of a non-nullable reference type without a default value must be
    /// present. (RespectRequiredConstructorParameters would also require the nullable ones, which payloads written
    /// with WhenWritingNull leave out.)
    /// </summary>
    public static void RequireNonNullableParameters(JsonTypeInfo info)
    {
        if (info.Kind != JsonTypeInfoKind.Object) return;
        foreach (var p in info.Properties)
            if (p.AssociatedParameter is { HasDefaultValue: false, IsNullable: false } a && !a.ParameterType.IsValueType)
                p.IsRequired = true;
    }

    /// <summary>A resolver with <see cref="RequireNonNullableParameters"/>.</summary>
    public static IJsonTypeInfoResolver Resolver() => new DefaultJsonTypeInfoResolver { Modifiers = { RequireNonNullableParameters } };

    sealed class NoNullElementsFactory : JsonConverterFactory
    {
        public override bool CanConvert(Type typeToConvert) => ElementOf(typeToConvert) is { IsValueType: false };

        public override JsonConverter CreateConverter(Type typeToConvert, JsonSerializerOptions options) =>
            (JsonConverter)Activator.CreateInstance(typeof(ListConverter<,>).MakeGenericType(typeToConvert, ElementOf(typeToConvert)!))!;

        static Type? ElementOf(Type type)
        {
            if (type.IsArray) return type.IsSZArray ? type.GetElementType() : null;
            if (!type.IsGenericType) return null;
            var d = type.GetGenericTypeDefinition();
            return d == typeof(List<>) || d == typeof(IReadOnlyList<>) || d == typeof(IList<>) || d == typeof(ICollection<>)
                || d == typeof(IReadOnlyCollection<>) || d == typeof(IEnumerable<>) ? type.GetGenericArguments()[0] : null;
        }
    }

    sealed class ListConverter<TList, T> : JsonConverter<TList>
    {
        public override TList Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        {
            if (reader.TokenType != JsonTokenType.StartArray) throw new JsonException($"Expected a list, found {reader.TokenType}.");
            var list = new List<T>();
            while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
            {
                if (reader.TokenType == JsonTokenType.Null) throw new JsonException("A list holds an empty (null) entry.");
                list.Add(JsonSerializer.Deserialize<T>(ref reader, options) ?? throw new JsonException("A list holds an empty (null) entry."));
            }
            return (TList)(object)(typeof(TList).IsArray ? list.ToArray() : list);
        }

        public override void Write(Utf8JsonWriter writer, TList value, JsonSerializerOptions options)
        {
            writer.WriteStartArray();
            foreach (var e in (IEnumerable<T>)value!) JsonSerializer.Serialize(writer, e, options);
            writer.WriteEndArray();
        }
    }
}
