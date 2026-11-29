using PCPorter.Migration.Items;
using PCPorter.Migration.Target;

namespace PCPorter.Migration.Restore;

/// <param name="Failures">Rows that could not be undone, in plain words; they stay in the journal and the next undo tries them again.</param>
public sealed record UndoResult(int Undone, IReadOnlyList<string> Failures)
{
    public bool Complete => Failures.Count == 0;
}

/// <summary>What undo needs besides the target: the items, for their own undo records.</summary>
public sealed record UndoServices
{
    public IReadOnlyList<IRestoreItem> Items { get; init; } = [];
    /// <summary>The context the items' Undo gets (its target is the inner target: undo is not journalled).</summary>
    public RestoreContext? Context { get; init; }
    /// <summary>Removes the sign-in task when the run made one.</summary>
    public ITaskScheduler? Tasks { get; init; }
}

/// <summary>
/// Undo (plan 8): the journal's rows in reverse. A value or file that was there comes back from the undo store; one
/// that was not is removed, with the registry key and the folders its change created; an item's own record goes to
/// the item's Undo; the sign-in task and its EXE copy are removed. Each row is marked undone as it is done, so an undo
/// that stops halfway (or a row that fails) is finished by the next one.
/// Rolling back one action (before it is retried) takes back its values and files only: a key or folder it created
/// may hold what later actions wrote, so its row is kept as a structure row in its place, and the whole run's undo
/// removes it in order. A folder that still holds something then (the owner's own files) is left.
/// </summary>
public static class RestoreUndo
{
    /// <param name="actionId">Only the rows of one action (an action retried after a crash or a failure is rolled back first).</param>
    public static UndoResult Apply(RestoreJournal journal, UndoStore store, ITargetSystem target, UndoServices services, long? actionId = null,
        CancellationToken ct = default) =>
        Apply(journal, store, target, services, actionId is null ? null : r => r.ActionId == actionId, keepStructure: actionId is not null, ct);

    /// <summary>
    /// Takes back only the rows <paramref name="rows"/> picks (the one-time policies after the first sign-in) and marks
    /// them undone. A key or folder such a row made may hold what other rows wrote, so it is kept as a structure row in
    /// its place, for the whole run's undo.
    /// </summary>
    public static UndoResult ApplyRows(RestoreJournal journal, UndoStore store, ITargetSystem target, UndoServices services, Func<JournalRow, bool> rows,
        CancellationToken ct = default) =>
        Apply(journal, store, target, services, rows, keepStructure: true, ct);

    static UndoResult Apply(RestoreJournal journal, UndoStore store, ITargetSystem target, UndoServices services, Func<JournalRow, bool>? pick,
        bool keepStructure, CancellationToken ct)
    {
        int undone = 0;
        var failures = new List<string>();
        var rows = journal.Rows().Where(r => r.State is RowState.Pending or RowState.Done && (pick is null || pick(r))).Reverse().ToList();
        foreach (var row in rows)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                if (keepStructure && Structure(row.Step) is { } kept)
                {
                    Revert(row.Step with { CreatedKey = null, CreatedFolders = null }, store, target, services, ct);
                    journal.Replace(row.Seq, kept);
                    continue;
                }
                Revert(row.Step, store, target, services, ct);
                journal.Mark(row.Seq, RowState.Undone);
                undone++;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException or InvalidDataException
                                          or System.Runtime.InteropServices.COMException)
            {
                failures.Add($"{row.Step.Target}: {e.Message}");
            }
        }
        return new UndoResult(undone, failures);
    }

    /// <summary>The key and folders a value or file row created, as a row of their own; null when it created none.</summary>
    static JournalStep? Structure(JournalStep s) =>
        s.Kind is JournalStep.Value or JournalStep.File or JournalStep.Structure && (s.CreatedKey is not null || s.CreatedFolders is { Count: > 0 })
            ? new JournalStep(JournalStep.Structure, s.Target) { Root = s.Root, CreatedKey = s.CreatedKey, CreatedFolders = s.CreatedFolders }
            : null;

    static void Revert(JournalStep s, UndoStore store, ITargetSystem target, UndoServices services, CancellationToken ct)
    {
        switch (s.Kind)
        {
            case JournalStep.Structure:
                foreach (var folder in s.CreatedFolders ?? []) target.DeleteEmptyFolder(folder);
                if (s is { Root: { } r, CreatedKey: { } k }) target.DeleteKey(r, k);
                break;
            case JournalStep.Value:
                var (root, key, name) = (s.Root!.Value, s.Key!, s.Name!);
                if (s.Existed) target.SetValue(root, key, name, store.ReadValue(s.Copy!));
                else
                {
                    target.DeleteValue(root, key, name);
                    if (s.CreatedKey is { } created) target.DeleteKey(root, created);
                }
                break;
            case JournalStep.File:
                if (s.Existed) using (var copy = store.Open(s.Copy!)) target.WriteFile(s.Target, copy);
                else
                {
                    target.DeleteFile(s.Target);
                    foreach (var folder in s.CreatedFolders ?? []) target.DeleteEmptyFolder(folder);
                }
                break;
            case JournalStep.Task:
                (services.Tasks ?? throw new InvalidOperationException("The Task Scheduler is needed to remove the sign-in task.")).Delete(s.Target);
                break;
            case JournalStep.Bin:
                SignInTask.DeleteCopy(s.Target);
                break;
            case JournalStep.Item:
                var item = services.Items.FirstOrDefault(i => i.Id == s.ItemId)
                           ?? throw new InvalidOperationException($"The item {s.ItemId} is not available to undo its step.");
                item.Undo(services.Context ?? throw new InvalidOperationException("No context to undo an item's step."), new UndoRecord(s.ItemId!, s.ItemKey!, s.ItemJson!), ct);
                break;
            // owner, zone, times: on a file this run made, which its own row removes; call: the item's record undoes it
        }
    }
}
