using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Data.Sqlite;
using Mofta7.Coordination;
using Mofta7.Inbox;
using Mofta7.Policies;

namespace Mofta7.Sqlite;

/// <summary>Owns a private data directory for one operator domain. Only approval and audit metadata are persisted here.</summary>
public sealed class SqliteJournal : IApprovalStore, IApprovalModeStore, IAuditLog, IDisposable
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() }
    };
    private readonly Lock _gate = new();
    private readonly FileStream _owner;
    private readonly SqliteConnection _db;
    private readonly TimeProvider _clock;
    private bool _disposed;

    public SqliteJournal(string directory, TimeProvider? clock = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        _clock = clock ?? TimeProvider.System;
        var root = Path.GetFullPath(directory);
        if (OperatingSystem.IsWindows()) Directory.CreateDirectory(root);
        else Directory.CreateDirectory(root, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        _owner = new FileStream(Path.Combine(root, "owner.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        _db = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(root, "mofta7.db"),
            Pooling = false
        }.ToString());
        try
        {
            _db.Open();
            using var schema = Command("""
                PRAGMA journal_mode=WAL;
                CREATE TABLE IF NOT EXISTS audit(seq INTEGER PRIMARY KEY, attempt TEXT, event TEXT NOT NULL);
                CREATE INDEX IF NOT EXISTS audit_by_attempt ON audit(attempt,seq);
                CREATE TABLE IF NOT EXISTS grants(scope TEXT PRIMARY KEY, id TEXT NOT NULL UNIQUE, grant_json TEXT NOT NULL);
                CREATE TABLE IF NOT EXISTS modes(seq INTEGER PRIMARY KEY, at TEXT NOT NULL, enabled INTEGER NOT NULL, reviewer TEXT NOT NULL);
                """);
            schema.ExecuteNonQuery();
            RecoverInterrupted();
        }
        catch { Dispose(); throw; }
    }

    private SqliteCommand Command(string sql, params (string Name, object? Value)[] args)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var command = _db.CreateCommand();
        command.CommandText = sql;
        foreach (var (name, value) in args) command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        return command;
    }

    private void RecoverInterrupted()
    {
        // The only live waiters were owned by the previous process. Never rehydrate a challenge or accept a stale answer.
        using var query = Command("""
            SELECT event FROM audit WHERE seq IN (SELECT MAX(seq) FROM audit WHERE attempt IS NOT NULL GROUP BY attempt)
            AND json_extract(event,'$.stage') IN ('Checking','AwaitingSignIn','SigningIn','SignedIn','Evaluating',
              'AwaitingApproval','Reviewed','Approved','TokenRequested','Discovering','Invoking')
            """);
        var unfinished = new List<AuditEvent>();
        using (var reader = query.ExecuteReader())
            while (reader.Read()) unfinished.Add(JsonSerializer.Deserialize<AuditEvent>(reader.GetString(0), Json)!);
        foreach (var item in unfinished) Append(item with { At = _clock.GetUtcNow(), Stage = AccessStage.Interrupted });
    }

    private void Append(AuditEvent entry)
    {
        using var cmd = Command("INSERT INTO audit(attempt,event) VALUES($attempt,$event)",
            ("$attempt", (entry.ActivityId ?? entry.Context?.RequestId)?.ToString("N")), ("$event", JsonSerializer.Serialize(entry, Json)));
        cmd.ExecuteNonQuery();
    }

    public ValueTask WriteAsync(AuditEvent entry, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_gate) Append(entry);
        return ValueTask.CompletedTask;
    }

    public ValueTask<IReadOnlyList<AuditRow>> ReadAsync(long before = long.MaxValue, int limit = 50, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_gate)
        {
            using var query = Command("SELECT seq,event FROM audit WHERE seq<$before ORDER BY seq DESC LIMIT $limit",
                ("$before", before), ("$limit", Math.Clamp(limit, 1, 200)));
            using var reader = query.ExecuteReader();
            var rows = new List<AuditRow>();
            while (reader.Read()) rows.Add(new(reader.GetInt64(0), JsonSerializer.Deserialize<AuditEvent>(reader.GetString(1), Json)!));
            return ValueTask.FromResult<IReadOnlyList<AuditRow>>(rows);
        }
    }

    public string? AutoApprovalReviewer
    {
        get
        {
            lock (_gate)
            {
                using var query = Command("SELECT CASE WHEN enabled=1 THEN reviewer END FROM modes ORDER BY seq DESC LIMIT 1");
                return query.ExecuteScalar() as string;
            }
        }
    }

    public void SetAutoApproval(bool enabled, string reviewer)
    {
        lock (_gate)
        {
            using var cmd = Command("INSERT INTO modes(at,enabled,reviewer) VALUES($at,$enabled,$actor)",
                ("$at", _clock.GetUtcNow().ToString("O")), ("$enabled", enabled), ("$actor", Metadata.Required(reviewer)));
            cmd.ExecuteNonQuery();
        }
    }

    public ValueTask<ApprovalGrant?> FindAsync(string scope, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_gate)
        {
            using var query = Command("SELECT grant_json FROM grants WHERE scope=$scope", ("$scope", scope));
            return ValueTask.FromResult(query.ExecuteScalar() is string json ? JsonSerializer.Deserialize<ApprovalGrant>(json, Json) : null);
        }
    }

    public ValueTask SaveAsync(ApprovalGrant grant, CancellationToken cancellationToken = default)
    {
        if (grant.SessionOnly) throw new ArgumentException("Cannot persist session grants.", nameof(grant));
        lock (_gate)
        {
            cancellationToken.ThrowIfCancellationRequested();
            using var cmd = Command("""
                INSERT INTO grants(scope,id,grant_json) VALUES($scope,$id,$json)
                ON CONFLICT(scope) DO UPDATE SET id=excluded.id,grant_json=excluded.grant_json
                """, ("$scope", grant.Scope), ("$id", grant.Id.ToString("N")), ("$json", JsonSerializer.Serialize(grant, Json)));
            cmd.ExecuteNonQuery();
        }
        return ValueTask.CompletedTask;
    }

    public ValueTask<bool> RevokeAsync(Guid id, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_gate)
        {
            using var cmd = Command("DELETE FROM grants WHERE id=$id", ("$id", id.ToString("N")));
            return ValueTask.FromResult(cmd.ExecuteNonQuery() == 1);
        }
    }

    public ValueTask<IReadOnlyList<ApprovalGrant>> ListAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_gate)
        {
            using var query = Command("SELECT grant_json FROM grants");
            using var reader = query.ExecuteReader();
            var grants = new List<ApprovalGrant>();
            while (reader.Read()) grants.Add(JsonSerializer.Deserialize<ApprovalGrant>(reader.GetString(0), Json)!);
            return ValueTask.FromResult<IReadOnlyList<ApprovalGrant>>(grants);
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            try { _db.Dispose(); }
            finally { _owner.Dispose(); }
        }
    }
}
