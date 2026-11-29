using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using PCPorter.Migration.Items;
using PCPorter.TestKit;

namespace PCPorter.Migration.Tests.Hostile;

/// <summary>
/// Task 7.2: hostile variants of the item payloads a backup holds, made from the payload types themselves: a payload
/// with every field filled, then one change at a time (a field left out, set to null, of the wrong kind, a list with a
/// null entry or emptied), plus garbage, truncations and deep nesting.
/// </summary>
public static class PayloadShapes
{
    static readonly JsonNamingPolicy Camel = JsonNamingPolicy.CamelCase;

    /// <summary>The types the restore reads with <see cref="ItemJson.Read{T}"/> from a backup's payloads or a run's actions.</summary>
    public static IReadOnlyList<Type> ReadTypes()
    {
        var asm = typeof(ItemJson).Assembly;
        var named = asm.GetTypes().Where(t => !t.IsAbstract && !t.IsGenericTypeDefinition && !t.IsEnum && !t.Name.Contains('<')
            && (t.Name.EndsWith("Payload", StringComparison.Ordinal) || t.Name is "StepJson" or "ShortcutStep" or "FileStepJson" or "PasswordStep"
                or "AppEntry" or "ChecklistEntry" or "QuarantineRow")).ToList();
        return [.. named.OrderBy(t => t.FullName, StringComparer.Ordinal), typeof(List<Migration.Restore.PairRecord>), typeof(List<string>)];
    }

    /// <summary>A JSON value of <paramref name="t"/> with every field filled in.</summary>
    public static JsonNode? Full(Type t, int depth = 0)
    {
        t = Nullable.GetUnderlyingType(t) ?? t;
        if (t == typeof(string)) return "x";
        if (t == typeof(bool)) return true;
        if (t.IsEnum) return JsonSerializer.SerializeToNode(Enum.GetValues(t).GetValue(0), t, ItemJson.Options);
        if (t.IsPrimitive || t == typeof(decimal)) return 1;
        if (t == typeof(DateTime) || t == typeof(DateTimeOffset)) return "2026-01-02T03:04:05Z";
        if (t == typeof(TimeSpan)) return "00:00:01";
        if (t == typeof(Guid)) return Guid.Empty.ToString();
        if (t == typeof(byte[])) return "AAAA";
        if (Element(t) is { } e) return new JsonArray(Full(e, depth + 1));
        if (DictionaryValue(t) is { } v) return new JsonObject { ["k"] = Full(v, depth + 1) };
        if (t == typeof(object) || depth > 8) return null;
        var obj = new JsonObject();
        if (t.GetConstructors().OrderByDescending(c => c.GetParameters().Length).FirstOrDefault() is { } ctor)
            foreach (var p in ctor.GetParameters()) obj[Camel.ConvertName(p.Name!)] = Full(p.ParameterType, depth + 1);
        foreach (var prop in t.GetProperties(BindingFlags.Public | BindingFlags.Instance))
            if (prop.SetMethod is { IsPublic: true } && !obj.ContainsKey(Camel.ConvertName(prop.Name)))
                obj[Camel.ConvertName(prop.Name)] = Full(prop.PropertyType, depth + 1);
        return obj;
    }

    /// <summary>The full payload of <paramref name="t"/>, then each one-change variant of it.</summary>
    public static IEnumerable<string> Variants(Type t)
    {
        var full = Full(t)!;
        yield return full.ToJsonString();
        foreach (var path in Paths(full, []))
        {
            foreach (var change in Changes)
            {
                var copy = full.DeepClone();
                if (Apply(copy, path, change)) yield return copy.ToJsonString();
            }
        }
    }

    /// <summary>Not a payload at all: other roots, garbage, deep nesting, a huge list.</summary>
    public static IEnumerable<string> Garbage()
    {
        foreach (var s in new[] { "", "null", "{}", "[]", "[null]", "\"x\"", "1", "true", "{\"a\":", "[{}]", "{\"users\": [null]}", "{\"apps\": [{}]}" }) yield return s;
        yield return new string('[', 10_000) + new string(']', 10_000);
        yield return string.Concat(Enumerable.Repeat("{\"a\":", 10_000)) + "1" + new string('}', 10_000);
        yield return "{\"apps\": [" + string.Join(",", Enumerable.Repeat("{}", 20_000)) + "]}";
        foreach (var b in Bounded.Garbage(100, 200, seed: 3)) yield return System.Text.Encoding.Latin1.GetString(b);
    }

    static readonly string[] Changes = ["remove", "null", "wrong", "null-entry", "empty"];

    static IEnumerable<object[]> Paths(JsonNode node, object[] at)
    {
        switch (node)
        {
            case JsonObject o:
                foreach (var (key, child) in o.ToList())
                {
                    object[] p = [.. at, key];
                    yield return p;
                    if (child is not null) foreach (var deeper in Paths(child, p)) yield return deeper;
                }
                break;
            case JsonArray a when a.Count > 0 && a[0] is { } first:
                object[] q = [.. at, 0];
                yield return q;
                foreach (var deeper in Paths(first, q)) yield return deeper;
                break;
        }
    }

    static bool Apply(JsonNode root, object[] path, string change)
    {
        var parent = root;
        foreach (var step in path[..^1]) parent = step is string k ? parent[k]! : parent[(int)step]!;
        var last = path[^1];
        var current = last is string key ? parent[key] : parent[(int)last];
        JsonNode? replacement;
        switch (change)
        {
            case "remove" when parent is JsonObject o:
                o.Remove((string)last);
                return true;
            case "null":
                replacement = null;
                break;
            case "wrong":
                replacement = current switch
                {
                    JsonObject => new JsonArray(),
                    JsonArray => new JsonObject(),
                    JsonValue v when v.GetValueKind() == JsonValueKind.String => 12345,
                    _ => "x",
                };
                break;
            case "null-entry" when current is JsonArray arr:
                arr.Add(null);
                return true;
            case "empty" when current is JsonArray arr:
                arr.Clear();
                return true;
            default:
                return false;
        }
        if (parent is JsonObject po) po[(string)last] = replacement;
        else ((JsonArray)parent)[(int)last] = replacement;
        return true;
    }

    public static Type? Element(Type t)
    {
        if (t.IsArray) return t.GetElementType();
        if (!t.IsGenericType) return null;
        var d = t.GetGenericTypeDefinition();
        return d == typeof(List<>) || d == typeof(IReadOnlyList<>) || d == typeof(IList<>) || d == typeof(ICollection<>)
            || d == typeof(IReadOnlyCollection<>) || d == typeof(IEnumerable<>) || d == typeof(HashSet<>) || d == typeof(IReadOnlySet<>)
            ? t.GetGenericArguments()[0] : null;
    }

    static Type? DictionaryValue(Type t) =>
        t.IsGenericType && t.GetGenericTypeDefinition() is var d && (d == typeof(Dictionary<,>) || d == typeof(IReadOnlyDictionary<,>) || d == typeof(IDictionary<,>))
            ? t.GetGenericArguments()[1] : null;

    static readonly NullabilityInfoContext Nullability = new();

    /// <summary>
    /// Where a read object breaks its own type: a null in a member declared non-nullable, or a null list entry
    /// (members of PCPorter types, recursively). Null when there is none.
    /// </summary>
    public static string? NullWhereNotAllowed(object? value, string at = "$", int depth = 0)
    {
        if (value is null || depth > 12) return null;
        var t = value.GetType();
        if (value is string || t.IsPrimitive || t.IsEnum || value is byte[]) return null;
        if (value is System.Collections.IEnumerable list && Element(t) is { IsValueType: false })
        {
            int i = 0;
            foreach (var e in list)
            {
                if (e is null) return $"{at}[{i}] is null";
                if (NullWhereNotAllowed(e, $"{at}[{i}]", depth + 1) is { } why) return why;
                i++;
            }
            return null;
        }
        if (t.Namespace?.StartsWith("PCPorter", StringComparison.Ordinal) != true) return null;
        foreach (var p in t.GetProperties(BindingFlags.Public | BindingFlags.Instance))
        {
            if (p.GetIndexParameters().Length > 0 || p.GetMethod is null || p.PropertyType.IsValueType) continue;
            if (p.GetCustomAttribute<System.Text.Json.Serialization.JsonIgnoreAttribute>() is not null) continue;
            if (p.SetMethod is null && t.GetConstructors().All(c => c.GetParameters().All(a => !string.Equals(a.Name, p.Name, StringComparison.OrdinalIgnoreCase)))) continue;
            var v = p.GetValue(value);
            if (v is null)
            {
                if (Nullability.Create(p).ReadState == NullabilityState.NotNull) return $"{at}.{p.Name} is null";
                continue;
            }
            if (NullWhereNotAllowed(v, $"{at}.{p.Name}", depth + 1) is { } why) return why;
        }
        return null;
    }
}
