namespace YequToolCollection.Features.Clipboard.Core;

/// <summary>The SQLite header and Tier migration ledger have independent versions.</summary>
public sealed record TierSchemaVersion(int UserVersion, long LastMigration);
