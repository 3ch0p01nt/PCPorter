using System.Text.Json;
using System.Text.RegularExpressions;
using PCPorter.Migration.Target;

namespace PCPorter.Migration.Restore;

/// <summary>
/// The copies undo needs (plan 8): each value or file a run overwrote or deleted, saved before the change into
/// %ProgramData%\PCPorter\undo\&lt;run&gt;\ (admin-only; in test mode under the redirected root). A copy of a secret
/// (an SSH key, a password export) is marked in its name (".secret") as well as in its journal row, so the canary test
/// (hard rule 11) can tell the marked copies from a leak.
/// </summary>
public sealed partial class UndoStore(string folder)
{
    public const string SecretSuffix = ".secret", CopySuffix = ".copy";

    [GeneratedRegex(@"^[0-9a-f]{32}\.(copy|secret)$", RegexOptions.CultureInvariant)] private static partial Regex NamePattern();

    public string Folder { get; } = Path.GetFullPath(folder);

    /// <summary>Saves a copy (flushed to the disk) and returns its name.</summary>
    public string Save(Stream content, bool secret)
    {
        Directory.CreateDirectory(Folder);
        var name = Guid.NewGuid().ToString("N") + (secret ? SecretSuffix : CopySuffix);
        using var fs = new FileStream(Path.Combine(Folder, name), FileMode.CreateNew, FileAccess.Write, FileShare.None);
        content.CopyTo(fs);
        fs.Flush(flushToDisk: true);
        return name;
    }

    public string Save(TargetValue value, bool secret) =>
        Save(new MemoryStream(JsonSerializer.SerializeToUtf8Bytes(new ValueJson(value.Type, value.Data))), secret);

    /// <exception cref="InvalidDataException">Not a copy name this store gives out.</exception>
    public Stream Open(string name) =>
        new FileStream(Path.Combine(Folder, Check(name)), FileMode.Open, FileAccess.Read, FileShare.Read);

    /// <exception cref="InvalidDataException">Not a copy name this store gives out, or a damaged copy (undo reports it for that row).</exception>
    public TargetValue ReadValue(string name)
    {
        using var s = Open(name);
        try
        {
            var v = JsonSerializer.Deserialize<ValueJson>(s, Json) ?? throw new InvalidDataException("An empty undo copy.");
            return new TargetValue(v.Type, v.Data);
        }
        catch (JsonException e) { throw new InvalidDataException($"The undo copy {name} is damaged ({e.Message}).", e); }
    }

    static readonly JsonSerializerOptions Json = new() { RespectNullableAnnotations = true, TypeInfoResolver = Core.Security.UntrustedJson.Resolver() };

    /// <summary>Removes every copy (after the run is undone, or when the owner keeps the move).</summary>
    public void Delete()
    {
        if (Directory.Exists(Folder)) Directory.Delete(Folder, recursive: true);
    }

    static string Check(string name) => NamePattern().IsMatch(name) ? name : throw new InvalidDataException($"\"{name}\" is not an undo copy.");

    sealed record ValueJson(Collectors.Sources.RegType Type, byte[] Data);
}
