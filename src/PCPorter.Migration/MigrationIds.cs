namespace PCPorter.Migration;

/// <summary>Ids of the migration items, as stored in backup.db (entries.item_id, item_payloads.item_id).</summary>
public static class MigrationIds
{
    /// <summary>Files and folders; stored under files\ in the backup.</summary>
    public const string Files = "files";
    /// <summary>Secrets (SecretPaths); stored only under secrets\ in the backup.</summary>
    public const string Secrets = "secrets";
}
