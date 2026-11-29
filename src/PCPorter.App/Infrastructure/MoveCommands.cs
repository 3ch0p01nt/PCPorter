using System.CommandLine;
using System.IO;
using PCPorter.App.Move;
using PCPorter.Core;
using PCPorter.Core.Cli;
using PCPorter.Core.Security;
using PCPorter.Migration.Backup;
using PCPorter.Migration.Reports;
using PCPorter.Migration.Restore;
using Serilog;

namespace PCPorter.App.Infrastructure;

/// <summary>
/// The move's commands (plan 11, task 6.4), on the same <see cref="BackupSession"/> and <see cref="RestoreSession"/> as
/// the wizards, with the tools from <see cref="MoveTools"/> (tests pass the test mode's):
/// <code>
/// pcporter backup --out E:\ [--offline D:\] [--users a,b] [--no-secrets] [--verify quick|full] [--json] [--quiet]
/// pcporter restore --from E:\PCPorter\&lt;backup&gt; [--plan-only] [--own-scan] [--json] [--quiet]
/// pcporter verify --from E:\PCPorter\&lt;backup&gt; [--mode quick|full] [--json]
/// pcporter undo --run &lt;run id&gt; [--from &lt;backup&gt;] [--json]
/// </code>
/// Exit codes (<see cref="ExitCodes"/>): 0 ok, 1 partial (some files or steps failed, a paused backup, copies that did
/// not match, an undo that did not finish), 2 failed, 3 refused input (not a backup, a refused drive, an unknown user or
/// run), 4 not elevated, 6 cancelled (Ctrl+C). Nobody is at the screen: a backup stops at its first pause (run it again
/// to go on), a restore skips the guided steps and never turns System Protection on.
/// </summary>
public static class MoveCommands
{
    public static Command[] Create(bool elevated, Func<MoveTools> tools) =>
        [Backup(elevated, tools), Restore(elevated, tools), Verify(tools), Undo(elevated, tools)];

    /// <summary>Restore and undo change this PC: administrator rights, except in the test mode (fakes and temp folders).</summary>
    public static bool NeedsElevation(bool elevated, MoveTools tools) => !elevated && !tools.IsTestMode;

    // ---- backup ----

    static Command Backup(bool elevated, Func<MoveTools> getTools)
    {
        var outOpt = new Option<string>("--out") { Description = "The backup drive or a folder on it (a backup made there before is topped up)", Required = true };
        var offline = new Option<string?>("--offline") { Description = "Back up another PC's Windows drive (for example D:\\) instead of this PC" };
        var users = new Option<string?>("--users") { Description = "Only these users' files, comma-separated (C:\\Users\\Public is kept)" };
        var noSecrets = new Option<bool>("--no-secrets") { Description = "Leave out the secrets (Wi-Fi keys, certificates, SSH keys, password vaults)" };
        var verify = new Option<string>("--verify") { Description = "Check the copies afterwards: quick (sizes) or full (every byte, the default)", DefaultValueFactory = _ => "full" };
        verify.AcceptOnlyFromAmong("quick", "full");
        var json = new Option<bool>("--json") { Description = "Print a machine-readable summary on stdout" };
        var quiet = new Option<bool>("--quiet") { Description = "No progress lines on stderr" };
        var cmd = new Command("backup", "Back up this PC (or an old PC's drive) for the move to a new PC") { outOpt, offline, users, noSecrets, verify, json, quiet };
        cmd.SetAction(parse =>
        {
            bool asJson = parse.GetValue(json);
            try
            {
                var tools = getTools();
                var drive = parse.GetValue(offline);
                var only = Names(parse.GetValue(users));
                if (only is { Count: 0 }) return CliOutput.Fail(asJson, "--users names no user.", ExitCodes.BadArguments);
                var choice = new BackupChoice(drive is null ? BackupFrom.ThisPc : BackupFrom.OtherDrive, parse.GetValue(outOpt)!)
                {
                    DriveRoot = drive,
                    OnlyUsers = only,
                    LeftOut = parse.GetValue(noSecrets) ? new HashSet<string>(["secrets"], StringComparer.Ordinal) : new HashSet<string>(StringComparer.Ordinal),
                    Verify = parse.GetValue(verify) == "quick" ? VerifyMode.Quick : VerifyMode.Full,
                };
                if (choice.From == BackupFrom.ThisPc && !tools.CanBackUpThisPc)
                    return CliOutput.Fail(asJson, tools.IsTestMode ? "The test mode never backs up this PC: use --offline with the fake old drive."
                        : "Run PCPorter as administrator to back up this PC (or use --offline for another PC's drive).", ExitCodes.NotElevated);

                using var cancel = new CliCancel();
                using var session = new BackupSession(tools, choice);
                var progress = new BackupLines(!asJson && !parse.GetValue(quiet));
                session.MakePreview(cancel.Token);
                if (session.UnknownUsers() is { Count: > 0 } unknown)
                    return CliOutput.Fail(asJson, $"No user named {string.Join(", ", unknown)} on the old PC.", ExitCodes.BadArguments);
                var r = session.Run(StopOnPause.Instance, progress, cancel.Token);
                int code = BackupExit(r);
                var (title, message, _) = MoveRules.BackupSummary(r);
                var folder = session.BackupFolder is { } f && Directory.Exists(f) ? f : null;
                var summary = new
                {
                    backupFolder = folder,
                    report = folder is null ? null : Path.Combine(folder, MoveFiles.Backup),
                    status = title,
                    copied = r.Run?.Copied, skipped = r.Run?.Skipped, failed = r.Run?.Failed, bytes = r.Run?.Bytes,
                    paused = r.Run?.Pause?.Message,
                    verify = r.Run?.Verify is { } v ? new { mode = v.Mode.ToString().ToLowerInvariant(), @checked = v.Checked, problems = v.Problems.Count } : null,
                    items = r.Items.Select(i => new { id = i.Id, ok = i.Ok, error = i.Error is null ? null : Redactor.Redact(i.Error) }),
                    refused = r.Preflight.Findings.Where(x => x.Level == PreflightLevel.Refuse).Select(x => Redactor.Redact(x.Message)),
                };
                var warnings = r.Preflight.Findings.Where(x => x.Level == PreflightLevel.Warn).Select(x => x.Message).ToList();
                CliOutput.Done(asJson, summary, $"{title}: {message}" + (folder is null ? "" : $"\nBackup: {folder}"), warnings, code);
                Log.Information("backup: {Status}, exit {Code}", title, code);
                return code;
            }
            catch (Exception ex) { return CliOutput.Fail(asJson, ex, "backup"); }
        });
        return cmd;
    }

    /// <summary>
    /// A backup's exit code: 3 when the pre-flight refused it (the drive, the old PC), 6 cancelled, 0 when everything
    /// ran and checked out, else 1 (paused at an unplugged or full drive, files not copied, copies that did not match, an
    /// item that failed): run it again on the same drive to go on.
    /// </summary>
    public static int BackupExit(BackupJobResult r) => r.Run switch
    {
        null => ExitCodes.BadArguments,
        { Cancelled: true } => ExitCodes.Cancelled,
        _ when r.Complete => ExitCodes.Ok,
        _ => ExitCodes.Partial,
    };

    static IReadOnlySet<string>? Names(string? list) => list is null ? null
        : list.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToHashSet(StringComparer.OrdinalIgnoreCase);

    /// <summary>The backup's progress on stderr: each new phase, and while copying at most one line every few seconds.</summary>
    sealed class BackupLines(bool on) : IProgress<BackupProgress>
    {
        BackupPhase? _phase;
        DateTime _last;
        public void Report(BackupProgress p)
        {
            if (!on) return;
            var now = DateTime.UtcNow;
            if (p.Phase == _phase && now - _last < TimeSpan.FromSeconds(5)) return;
            _phase = p.Phase;
            _last = now;
            Console.Error.WriteLine(MoveRules.BackupLine(p));
        }
    }

    // ---- restore ----

    static Command Restore(bool elevated, Func<MoveTools> getTools)
    {
        var from = new Option<string>("--from") { Description = "The backup folder (the one with backup.db), or the drive's PCPorter folder", Required = true };
        var planOnly = new Option<bool>("--plan-only") { Description = "Print the review (what the restore would do) as JSON; nothing is written" };
        var ownScan = new Option<bool>("--own-scan") { Description = "Microsoft Defender is not in charge here and you scanned the backup with your own antivirus" };
        var json = new Option<bool>("--json") { Description = "Print a machine-readable summary on stdout" };
        var quiet = new Option<bool>("--quiet") { Description = "No progress lines on stderr" };
        var cmd = new Command("restore", "Restore a backup onto this PC for the signed-in user (safe defaults; or --plan-only)") { from, planOnly, ownScan, json, quiet };
        cmd.SetAction(parse =>
        {
            bool asJson = parse.GetValue(json), plan = parse.GetValue(planOnly), talk = !asJson && !parse.GetValue(quiet);
            try
            {
                var tools = getTools();
                if (!plan && NeedsElevation(elevated, tools)) return CliOutput.Fail(asJson, "Run PCPorter as administrator to restore onto this PC.", ExitCodes.NotElevated);
                using var cancel = new CliCancel();
                using var session = new RestoreSession(tools, NoGuidedSteps.Instance);
                session.Open(RestoreFrom.BackupFolder, parse.GetValue(from)!, cancel.Token);

                if (plan)
                {
                    // The review only reads the backup and this PC (hard rule 9): no scan, no run, no journal.
                    var review = session.BuildReview(cancel.Token);
                    Console.Out.WriteLine(review.ToJson());
                    if (talk)
                    {
                        var (steps, bytes) = ReviewNode.Totals(ReviewNode.Build(review));
                        Console.Error.WriteLine($"The restore would take {steps:N0} steps ({Core.Drives.SaveDrive.Size(bytes)} of files) with the safe defaults. Nothing was written.");
                    }
                    return ExitCodes.Ok;
                }

                if (session.Unfinished() is [.., var pending])
                    return CliOutput.Fail(asJson, $"A restore of this backup was not finished (run {pending.RunId}). Continue it from PCPorter's Move page, or undo it: pcporter undo --run {pending.RunId}", ExitCodes.BadArguments);
                if (talk) Console.Error.WriteLine("Scanning the backup with Microsoft Defender...");
                var scan = session.RunScan(cancel.Token);
                if (!scan.CanRestore && parse.GetValue(ownScan)) scan = session.ConfirmOwnScan();
                if (!scan.CanRestore)
                    return CliOutput.Fail(asJson, scan.Message + " Scan the backup with your antivirus, then run the restore again with --own-scan.", ExitCodes.Failed);
                var selected = ReviewNode.Selected(ReviewNode.Build(session.BuildReview(cancel.Token)));
                if (selected.Count == 0)
                {
                    CliOutput.Done(asJson, new { runId = (string?)null, done = 0 }, "Nothing to restore: no step is ticked by default.", [], ExitCodes.Ok);
                    return ExitCodes.Ok;
                }
                var hooks = new RestoreHooks(NoRestorePause.Instance, () => false,
                    talk ? (done, total, label) => Console.Error.WriteLine(MoveRules.RestoreLine(done, total, label)) : null);
                var r = session.Run(selected, hooks, cancel.Token);
                int code = RestoreExit(r, cancel.Token.IsCancellationRequested);
                var (title, message, _) = MoveRules.RestoreSummary(r);
                var summary = new
                {
                    runId = r.RunId, state = r.State.ToString(), status = title, done = r.Done, skipped = r.Skipped, failed = r.Failed,
                    waitingForSignIn = r.WaitingForSignIn, restorePoint = r.RestorePoint?.Message, signIn = r.SignIn?.Why,
                    runFolder = session.Paths.RunFolder(r.RunId),
                    failures = r.Actions.Where(a => a.Status == ActionStatus.Failed).Select(a => Redactor.Redact($"{a.Label}: {a.Note}")),
                    problems = r.Problems.Select(Redactor.Redact),
                };
                CliOutput.Done(asJson, summary, $"{title}: {message}\nRun {r.RunId} (undo it with: pcporter undo --run {r.RunId})", r.Pages?.Problems ?? [], code);
                Log.Information("restore {Run}: {Status}, exit {Code}", r.RunId, title, code);
                return code;
            }
            catch (Exception ex) { return CliOutput.Fail(asJson, ex, "restore"); }
        });
        return cmd;
    }

    /// <summary>A restore's exit code: 6 cancelled, 1 stopped or with failed steps or problems, else 0 (also when only the after-sign-in part waits).</summary>
    public static int RestoreExit(RestoreRunResult r, bool cancelled) =>
        r.Stopped && cancelled ? ExitCodes.Cancelled
        : r.Stopped || r.Failed > 0 || r.Problems.Count > 0 ? ExitCodes.Partial
        : ExitCodes.Ok;

    // ---- verify ----

    static Command Verify(Func<MoveTools> getTools)
    {
        var from = new Option<string>("--from") { Description = "The backup folder (the one with backup.db), or the drive's PCPorter folder", Required = true };
        var mode = new Option<string>("--mode") { Description = "quick (sizes) or full (every byte, the default)", DefaultValueFactory = _ => "full" };
        mode.AcceptOnlyFromAmong("quick", "full");
        var json = new Option<bool>("--json") { Description = "Print a machine-readable summary on stdout" };
        var cmd = new Command("verify", "Read a backup's copies back and compare them with what was copied (a copy that does not match is copied again by the next top-up)") { from, mode, json };
        cmd.SetAction(parse =>
        {
            bool asJson = parse.GetValue(json);
            try
            {
                using var cancel = new CliCancel();
                var r = BackupSession.Verify(parse.GetValue(from)!, parse.GetValue(mode) == "quick" ? VerifyMode.Quick : VerifyMode.Full, cancel.Token);
                int code = VerifyExit(r);
                var problems = r.Problems.Select(p => Redactor.Redact($"{p.RelPath}: {p.Why}")).ToList();
                var text = r.Ok ? $"Every copy checked out ({r.Checked:N0} files)." : $"{r.Problems.Count:N0} of {r.Checked:N0} copies did not match. Run the backup again with --out \"{Path.TrimEndingDirectorySeparator(Path.GetFullPath(parse.GetValue(from)!))}\" to copy them again.\n" + string.Join("\n", problems.Take(50));
                CliOutput.Done(asJson, new { mode = r.Mode.ToString().ToLowerInvariant(), @checked = r.Checked, problems }, text, [], code);
                return code;
            }
            catch (Exception ex) { return CliOutput.Fail(asJson, ex, "verify"); }
        });
        return cmd;
    }

    public static int VerifyExit(VerifyResult r) => r.Ok ? ExitCodes.Ok : ExitCodes.Partial;

    // ---- undo ----

    static Command Undo(bool elevated, Func<MoveTools> getTools)
    {
        var run = new Option<string>("--run") { Description = "The restore run to undo (its id, as the restore printed it)", Required = true };
        var from = new Option<string?>("--from") { Description = "The backup folder, when it is no longer where the restore read it" };
        var json = new Option<bool>("--json") { Description = "Print a machine-readable summary on stdout" };
        var cmd = new Command("undo", "Undo a restore run on this PC: what it changed is put back") { run, from, json };
        cmd.SetAction(parse =>
        {
            bool asJson = parse.GetValue(json);
            try
            {
                var tools = getTools();
                if (NeedsElevation(elevated, tools)) return CliOutput.Fail(asJson, "Run PCPorter as administrator to undo a restore.", ExitCodes.NotElevated);
                var id = parse.GetValue(run)!;
                if (!RestorePaths.IsRunId(id)) return CliOutput.Fail(asJson, "That is not a restore run id.", ExitCodes.BadArguments);
                var kept = KeptRuns.Read(tools.Paths()).FirstOrDefault(k => k.Run.RunId == id);
                if (kept is null) return CliOutput.Fail(asJson, $"Restore run {id} is not on this PC.", ExitCodes.BadArguments);
                if (kept.Run.State == RunState.Undone)
                {
                    CliOutput.Done(asJson, new { runId = id, undone = 0, complete = true }, $"Restore run {id} was already undone.", [], ExitCodes.Ok);
                    return ExitCodes.Ok;
                }
                var source = parse.GetValue(from) is { } folder ? (RestoreFrom.BackupFolder, folder) : KeptRuns.SourceOf(kept);
                if (source is not var (kind, path))
                    return CliOutput.Fail(asJson, "Where this restore's backup was is not recorded: pass the backup folder with --from.", ExitCodes.BadArguments);

                using var cancel = new CliCancel();
                using var session = new RestoreSession(tools, NoGuidedSteps.Instance);
                session.Open(kind, path, cancel.Token);
                var r = session.Undo(id, cancel.Token);
                int code = r.Complete ? ExitCodes.Ok : ExitCodes.Partial;
                var failures = r.Failures.Select(Redactor.Redact).ToList();
                CliOutput.Done(asJson, new { runId = id, undone = r.Undone, complete = r.Complete, failures },
                    r.Complete ? $"Undone: everything restore run {id} changed was put back ({r.Undone:N0} changes)." : "Undo did not finish; run it again to try the rest.\n" + string.Join("\n", failures),
                    [], code);
                Log.Information("undo {Run}: complete {Complete}, exit {Code}", id, r.Complete, code);
                return code;
            }
            catch (Exception ex) { return CliOutput.Fail(asJson, ex, "undo"); }
        });
        return cmd;
    }
}
