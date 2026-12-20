using System.Text.Json;
using Microsoft.Data.Sqlite;
using Mofta7.Coordination;
using Mofta7.Policies;

namespace Mofta7.Sqlite;

public sealed partial class SqliteJournal
{
    private const string Unbound = "import:";

    /// <summary>Opt in to adopting an imported rule by recomputing its original full fingerprint from trusted live
    /// metadata. Return null if equivalence cannot be established. Only consulted on the first matching review.</summary>
    public Func<ApprovalChallenge, string?>? ImportedScope { get; init; }

    public ValueTask<ApprovalGrant?> FindForReviewAsync(ApprovalChallenge challenge, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var lookup = ImportedScope;
        if (lookup == null || challenge.Context.Account == null ||
            challenge.Remember.Kind is RetentionKind.Session or RetentionKind.Disabled)
            return FindAsync(challenge.Scope, cancellationToken);

        lock (_gate)
        {
            var current = Find(challenge.Scope);
            if (current != null) return ValueTask.FromResult<ApprovalGrant?>(current);
            var previous = lookup(challenge);
            if (previous == null) return ValueTask.FromResult<ApprovalGrant?>(null);
            var old = Find(Unbound + Metadata.Required(previous));
            if (old == null || !old.IsActive(_clock.GetUtcNow()) || old.Scope != Unbound + previous ||
                old.Context.Application != challenge.Context.Application || old.Context.Initiator != challenge.Context.Initiator ||
                old.Context.Action != challenge.Context.Action || old.Context.Purpose != challenge.Context.Purpose ||
                old.Context.Revision != challenge.Context.Revision ||
                old.Context.Resource != challenge.Context.Resource || old.Context.Endpoint != challenge.Context.Endpoint ||
                (old.Context.Account != null && old.Context.Account.Id != challenge.Context.Account.Id) ||
                !old.Context.Scopes.SequenceEqual(challenge.Context.Scopes, StringComparer.Ordinal) ||
                !old.Context.Capabilities.SequenceEqual(challenge.Context.Capabilities, StringComparer.Ordinal))
                return ValueTask.FromResult<ApprovalGrant?>(null);
            // Move, never copy: revocation cannot resurrect the import on a subsequent lookup or restart.
            var until = old.ExpiresAt;
            var limit = challenge.Remember.Duration is { } duration ? old.Created.Add(duration) : challenge.Remember.ExpiresAt;
            if (limit != null && (until == null || until > limit)) until = limit;
            if (until <= _clock.GetUtcNow()) return ValueTask.FromResult<ApprovalGrant?>(null);
            var bound = old with
            {
                Scope = challenge.Scope,
                ExpiresAt = until,
                Context = old.Context with
                {
                    Account = challenge.Context.Account,
                    Binding = challenge.Context.Binding,
                    Attributes = challenge.Context.Attributes.SetItems(old.Context.Attributes)
                }
            };
            cancellationToken.ThrowIfCancellationRequested();
            using var cmd = Command("UPDATE grants SET scope=$new,grant_json=$json WHERE scope=$old AND id=$id",
                ("$new", bound.Scope), ("$json", JsonSerializer.Serialize(bound, Json)),
                ("$old", Unbound + previous), ("$id", old.Id.ToString("N")));
            if (cmd.ExecuteNonQuery() != 1) throw new Mofta7Exception(AuthError.Revoked);
            return ValueTask.FromResult<ApprovalGrant?>(bound);
        }
    }

    /// <summary>Run a trusted schema conversion under the owner lock. Both the data and completion marker commit together.</summary>
    public bool ImportOnce(string name, Action<ImportSession> migrate)
    {
        ArgumentNullException.ThrowIfNull(migrate);
        lock (_gate)
        {
            using var tx = _db.BeginTransaction();
            using var marker = Command("INSERT OR IGNORE INTO mofta7_imports(name) VALUES($name)", ("$name", Metadata.Required(name)));
            marker.Transaction = tx;
            if (marker.ExecuteNonQuery() != 1) return false;
            migrate(new ImportSession(this, tx));
            tx.Commit();
            RecoverInterrupted();
            return true;
        }
    }

    /// <summary>Valid only inside the synchronous ImportOnce callback. All input must be trusted, non-secret metadata.</summary>
    public sealed class ImportSession
    {
        private readonly SqliteJournal _journal;
        private readonly SqliteTransaction _transaction;

        internal ImportSession(SqliteJournal journal, SqliteTransaction transaction) =>
            (_journal, _transaction) = (journal, transaction);

        /// <summary>For a host's legacy schema. Dispose the command before leaving the callback.</summary>
        public SqliteCommand Command(string sql)
        {
            if (_transaction.Connection == null) throw new InvalidOperationException("Import already completed.");
            var cmd = _journal.Command(sql);
            cmd.Transaction = _transaction;
            return cmd;
        }

        public void AddHistory(AuditRow row) => _journal.Append(row.Event, _transaction, row.Sequence);

        public void AddMode(DateTimeOffset at, bool enabled, string reviewer)
        {
            using var cmd = Command("INSERT INTO modes(at,enabled,reviewer) VALUES($at,$enabled,$actor)");
            cmd.Parameters.AddWithValue("$at", at.ToString("O"));
            cmd.Parameters.AddWithValue("$enabled", enabled);
            cmd.Parameters.AddWithValue("$actor", Metadata.Required(reviewer));
            cmd.ExecuteNonQuery();
        }

        /// <summary>Keep an old grant visible and revocable, but inert until its previous scope has been proven.</summary>
        public void AddUnboundGrant(ApprovalGrant grant)
        {
            if (grant.SessionOnly || grant.Id == Guid.Empty) throw new ArgumentException("Expected a durable, identifiable grant.", nameof(grant));
            var unbound = grant with { Scope = Unbound + Metadata.Required(grant.Scope) };
            using var cmd = Command("INSERT INTO grants(scope,id,grant_json) VALUES($scope,$id,$data)");
            cmd.Parameters.AddWithValue("$scope", unbound.Scope);
            cmd.Parameters.AddWithValue("$id", grant.Id.ToString("N"));
            cmd.Parameters.AddWithValue("$data", JsonSerializer.Serialize(unbound, Json));
            cmd.ExecuteNonQuery();
        }
    }
}
