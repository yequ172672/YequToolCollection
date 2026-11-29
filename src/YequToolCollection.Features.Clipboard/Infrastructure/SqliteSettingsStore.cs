using System.Text.Json;
using System.Text.Json.Nodes;
using YequToolCollection.Features.Clipboard.Core;
using Microsoft.Data.Sqlite;

namespace YequToolCollection.Features.Clipboard.Infrastructure;

public sealed class SqliteSettingsStore : ISettingsStore
{
    private readonly TierStorage storage;
    private readonly ISecretProtector secrets;
    internal event Action<string, string>? Changed;

    internal SqliteSettingsStore(TierStorage storage, ISecretProtector secrets)
    {
        this.storage = storage;
        this.secrets = secrets;
    }

    internal AppSettings Load(SqliteTransaction transaction)
    {
        var settings = transaction.Read("SELECT key,value FROM settings", row => (row.GetString(0), row.GetString(1)));
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        var unavailable = new List<string>();
        foreach (var (key, stored) in settings)
        {
            if (!IsProtected(key))
                values.Add(key, stored);
            else if (secrets.TryUnprotect(stored, out string literal))
                values.Add(key, literal);
            else
                unavailable.Add(key);
        }
        return new(values, unavailable);
    }

    public Task<AppSettings> LoadAsync(CancellationToken cancellationToken = default) =>
        storage.ReadAsync(Load, cancellationToken);

    public Task SaveAsync(IReadOnlyDictionary<string, string> changes, CancellationToken cancellationToken = default)
    {
        var edits = changes.ToArray();
        return storage.WriteAsync(connection =>
        {
            using var transaction = connection.BeginTransaction();
            foreach (var (key, value) in edits)
                SaveSetting(transaction, key, value);
            transaction.Commit();
            foreach (var (key, value) in edits)
                Changed?.Invoke(key, value);
            return true;
        }, cancellationToken);
    }

    public Task PatchJsonObjectAsync(string key, IReadOnlyDictionary<string, JsonElement> fields,
        CancellationToken cancellationToken = default)
    {
        var edits = fields.Select(field => (field.Key, field.Value.Clone())).ToArray();
        return storage.WriteAsync(connection =>
        {
            using var transaction = connection.BeginTransaction();
            string? value = ReadRaw(transaction, key);
            if (value is not null && IsProtected(key) && !secrets.TryUnprotect(value, out value))
                throw Unavailable(key);
            var settings = value is null ? new JsonObject() : JsonNode.Parse(value) as JsonObject
                ?? throw new InvalidDataException($"Setting '{key}' does not contain a JSON object.");
            foreach (var (name, element) in edits)
                settings[name] = JsonNode.Parse(element.GetRawText());
            SaveSetting(transaction, key, settings.ToJsonString());
            transaction.Commit();
            return true;
        }, cancellationToken);
    }

    private void SaveSetting(SqliteTransaction transaction, string key, string value)
    {
        string stored = value;
        if (IsProtected(key))
        {
            bool googleCredential = TagPolicy.EqualsAsciiIgnoreCase(key, GoogleOAuthClient.SessionKey) ||
                TagPolicy.EqualsAsciiIgnoreCase(key, GoogleOAuthClient.ClientSecretKey);
            string? existing = ReadRaw(transaction, key);
            if (existing is not null)
            {
                if (!secrets.TryUnprotect(existing, out string literal))
                {
                    if (string.IsNullOrWhiteSpace(value))
                        return;
                    throw Unavailable(key);
                }
                if (value == literal)
                    return;
                if (!googleCredential && IsLegacy(existing))
                    storage.BackupBeforeLegacyRewrite();
            }
            stored = value.Length == 0 ? "" :
                googleCredential ? TierSecretProtector.ProtectWithDpapi(value) : secrets.Protect(value);
        }
        transaction.Execute("""
            INSERT INTO settings(key,value) VALUES($key,$value)
            ON CONFLICT(key) DO UPDATE SET value=excluded.value
            """, ("$key", key), ("$value", stored));
    }

    internal Task ClearGoogleSessionAsync(CancellationToken token) =>
        storage.WriteAsync(connection =>
        {
            using var transaction = connection.BeginTransaction();
            transaction.Execute("DELETE FROM settings WHERE key=$key", ("$key", GoogleOAuthClient.SessionKey));
            transaction.Commit();
            return true;
        }, token);

    private static string? ReadRaw(SqliteTransaction transaction, string key) =>
        (string?)transaction.Scalar("SELECT value FROM settings WHERE key=$key", ("$key", key));

    private static InvalidDataException Unavailable(string key) =>
        new($"Setting '{key}' is unavailable. Its stored value was preserved.");

    public Task<bool> ConsumeAutostartPendingAsync(CancellationToken cancellationToken = default) =>
        storage.WriteAsync(connection =>
        {
            using var transaction = connection.BeginTransaction();
            int count = transaction.Execute("DELETE FROM settings WHERE key=$key AND value='true'", ("$key", AppSettings.AutostartPendingKey));
            transaction.Commit();
            return count != 0;
        }, cancellationToken);

    internal static bool IsLegacy(string? value) => value is not null &&
        (value.StartsWith("plain:", StringComparison.Ordinal) || value.StartsWith("dpapi:", StringComparison.Ordinal));

    private static bool IsProtected(string key) =>
        TierSecretProtector.ProtectedSettingKeys.Any(candidate => TagPolicy.EqualsAsciiIgnoreCase(candidate, key));
}
