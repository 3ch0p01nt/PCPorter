using System.Text.Json;
using PCPorter.Collectors.Sources;
using PCPorter.Migration.Settings;
using PCPorter.TestKit;

namespace PCPorter.Migration.Tests.Settings;

/// <summary>The fake old drive with bob's settings, read the way an old-drive backup reads it (offline hives, confined).</summary>
public sealed class SettingsFixture : IDisposable
{
    readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory("pcporter-settings");

    public SettingsFixture(bool plantFiles = true, SettingsTools? tools = null)
    {
        Drive = OldPcDrive.Create();
        if (plantFiles) Drive.AddSettings();
        Source = new OfflineSource(Drive.Root, runningWindowsDrive: @"Z:\");
        Context = new SettingsContext(Source, Source.Users, BackupFolder, Path.Combine(_dir.FullName, "work"), tools ?? new SettingsTools());
    }

    public OldPcDrive Drive { get; }
    public OfflineSource Source { get; }
    public SettingsContext Context { get; set; }
    public string BackupFolder => Path.Combine(_dir.FullName, "backup");

    /// <summary>The group's payload JSON, read confined to the old drive.</summary>
    public string Read(ISettingsGroup group, List<string>? notes = null)
    {
        using (SourceFiles.Confine(Drive.Root))
            return group.Read(Context, notes ?? [], CancellationToken.None);
    }

    /// <summary>The payload with the temp drive's path replaced, for golden files.</summary>
    public string Scrub(string json) => json.Replace(JsonEncodedText.Encode(Drive.Root.TrimEnd('\\')).ToString(), "<drive>");

    public void Dispose()
    {
        Source.Dispose();
        Drive.Dispose();
        TempTree.Remove(_dir.FullName);
    }
}
