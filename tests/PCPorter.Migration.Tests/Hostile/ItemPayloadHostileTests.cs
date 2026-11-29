using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Text;
using System.Text.Json;
using PCPorter.Migration.Backup;
using PCPorter.Migration.Items;
using PCPorter.Migration.Quarantine;
using PCPorter.Migration.Restore;
using PCPorter.Migration.Settings;
using PCPorter.TestKit;
using Xunit.Abstractions;

namespace PCPorter.Migration.Tests.Hostile;

/// <summary>
/// Task 7.2: the item payloads of a stranger's backup (and the actions a run keeps) are read with
/// <see cref="ItemJson.Read{T}"/>. Whatever they hold, the read gives a whole object (no null where its type has
/// none, no null list entry) or a <see cref="JsonException"/>, and the review of every item never fails with an
/// exception <see cref="RestoreReview.Build"/> does not catch.
/// </summary>
public sealed class ItemPayloadHostileTests(ITestOutputHelper output)
{
    const string Me = "S-1-5-21-1-2-3-1001";

    static readonly MethodInfo ReadMethod = typeof(ItemJson).GetMethod(nameof(ItemJson.Read))!;

    static object Read(Type t, string json)
    {
        try { return ReadMethod.MakeGenericMethod(t).Invoke(null, [json])!; }
        catch (TargetInvocationException e) { ExceptionDispatchInfo.Throw(e.InnerException!); throw; }
    }

    [Fact]
    public void Every_payload_type_reads_as_a_whole_object_or_a_JsonException()
    {
        int cases = 0;
        foreach (var t in PayloadShapes.ReadTypes())
        {
            Bounded.Each(PayloadShapes.Variants(t).Concat(PayloadShapes.Garbage()), json =>
            {
                cases++;
                var value = Read(t, json);
                if (PayloadShapes.NullWhereNotAllowed(value) is { } why) throw new Xunit.Sdk.XunitException($"{t.Name}: {why}");
            }, 8 * Bounded.MB, typeof(JsonException));
        }
        output.WriteLine($"{PayloadShapes.ReadTypes().Count} types, {cases} payloads");
        Assert.True(PayloadShapes.ReadTypes().Count >= 20);
    }

    [Fact]
    public void A_payload_with_a_missing_field_or_a_null_entry_is_a_JsonException()
    {
        Assert.Throws<JsonException>(() => ItemJson.Read<AppsPayload>("{\"apps\": [null], \"notes\": []}"));
        Assert.Throws<JsonException>(() => ItemJson.Read<AppsPayload>("{\"notes\": []}"));
        Assert.Throws<JsonException>(() => ItemJson.Read<AppsPayload>("{\"apps\": null, \"notes\": []}"));
        Assert.Throws<JsonException>(() => ItemJson.Read<List<PairRecord>>("[{\"oldName\": \"bob\", \"mode\": \"pair\"}]"));
        Assert.Throws<JsonException>(() => ItemJson.Read<List<string>>("[\"a\", null]"));
        // What the items write still reads back, nulls left out included.
        var pair = new PairRecord("S-1-5-21-9", "bob", PairMode.Pair, null);
        Assert.Equal(pair, Assert.Single(ItemJson.Read<List<PairRecord>>(ItemJson.Write(new List<PairRecord> { pair }))));
        Assert.Equal(["a", "b"], ItemJson.Read<string[]>("[\"a\", \"b\"]"));
    }

    [Fact]
    public void The_review_of_every_item_survives_any_payload()
    {
        IRestorePreview[] items =
        [
            new FilesItem(), new AppsItem(), new AppDataItem(), new GameLibrariesItem(), new SettingsItem(), new BrowsersItem(),
            new SecretsItem(), new ChecklistItem(), new DesktopPhotoItem(), new AppShortcutsItem(),
        ];
        var target = new FakeTargetSystem(Me);
        NewPcAccount[] accounts = [new(Me, "dennis", @"C:\Users\dennis")];
        int count = 0;
        var cases = PayloadShapes.ReadTypes().Where(t => t.Name.EndsWith("Payload", StringComparison.Ordinal))
            .SelectMany(PayloadShapes.Variants).Concat(PayloadShapes.Garbage());
        Bounded.Each(cases, json =>
        {
            count++;
            var reader = new HostileReader(json);
            IReadOnlyList<UserPair> pairs;
            try { pairs = UserPairing.Default(reader, accounts, target); }
            catch (JsonException) { pairs = []; }                     // opening such a backup fails with its message (RestoreSession, the CLI)
            var review = RestoreReview.Build(items, new RestoreContext(reader, target) { Pairs = pairs });
            Assert.Equal(items.Length, review.Items.Count);
        }, 16 * Bounded.MB);
        output.WriteLine($"{count} payloads reviewed by {items.Length} items");
        Assert.Empty(target.Writes);
    }

    /// <summary>A backup whose every payload and every kept file is <paramref name="json"/>.</summary>
    sealed class HostileReader(string json) : IBackupReader
    {
        public BackupReaderKind Kind => BackupReaderKind.Folder;
        public string ScanRoot => @"E:\PCPorter\OLDPC_20261128T100000Z_abc123";
        public string? Meta(string key) => json;
        public IReadOnlyList<BackupUser> Users() => [new("S-1-5-21-9-9-9-1001", "bob", @"C:\Users\bob", true)];
        public string? Payload(string itemId, string key) => json;
        public IReadOnlyList<string> PayloadKeys(string itemId) => ["x"];
        public IReadOnlyList<BackupEntry> Entries(string? itemId = null, EntryStatus? status = null) => [];
        public IReadOnlyList<QuarantineRow> Quarantine() => [];
        public string ScanPathOf(BackupEntry entry) => Path.Combine(ScanRoot, entry.RelPath);
        public string? QuarantinedFile(QuarantineRow row) => null;
        public Stream OpenQuarantined(QuarantineRow row) => throw new UnauthorizedAccessException("not held");
        public Stream OpenEntry(BackupEntry entry) => throw new InvalidOperationException("no rows");
        public Stream OpenStored(string relPath) => new MemoryStream(Encoding.UTF8.GetBytes(json));
        public void Dispose() { }
    }
}
