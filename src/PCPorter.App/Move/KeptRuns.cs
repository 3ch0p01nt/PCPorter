using PCPorter.Migration.Items;
using PCPorter.Migration.Restore;

namespace PCPorter.App.Move;

/// <summary>What a restore reads: a backup folder, the old PC's drive read directly, or a disk image of it.</summary>
public enum RestoreFrom { BackupFolder, OldDrive, Image }

/// <summary>
/// The restore runs kept on this PC (%ProgramData%\PCPorter\restore), as the Move page needs them: who each run paired
/// (Finish my move), whether it is pending (Continue or Undo), and where its backup was.
/// </summary>
public static class KeptRuns
{
    /// <summary>The journal meta that says where the run's backup was (kind|path), so Continue and the sign-in task's start find it again.</summary>
    public const string SourceMeta = "pcporter_source";

    public static string Source(RestoreFrom from, string path) => $"{from}|{path}";

    /// <summary>Every run kept on this PC with its pairs and where its backup was; none when the folder is not there yet.</summary>
    public static IReadOnlyList<KeptRun> Read(RestorePaths paths)
    {
        var list = new List<KeptRun>();
        foreach (var run in RestoreRuns.All(paths))
        {
            using var j = RestoreJournal.Open(paths.RunFolder(run.RunId));
            IReadOnlyList<PairRecord> pairs = [];
            if (j.Meta(FinishMyMove.PairsMeta) is { } json)
                try { pairs = ItemJson.Read<List<PairRecord>>(json); }
                catch (System.Text.Json.JsonException) { }
            list.Add(new KeptRun(run, pairs, j.Meta(SourceMeta)));
        }
        return list;
    }

    /// <summary>Where a kept run's backup was: its kind and path, or null when it was not recorded.</summary>
    public static (RestoreFrom From, string Path)? SourceOf(KeptRun run) =>
        run.Source?.Split('|', 2) is [var kind, var path] && Enum.TryParse<RestoreFrom>(kind, out var from) && path.Length > 0 ? (from, path) : null;
}
