using Microsoft.Extensions.DependencyInjection;
using Mofta7.Sqlite;

namespace Mofta7;

/// <summary>Fluent registration supplied by the optional SQLite journal.</summary>
public static class SqliteRegistration
{
    public static Mofta7Builder AddSqliteStore(this Mofta7Builder builder, string directory, bool persistAutoApproval = false) =>
        builder.AddJournal(s => new SqliteJournal(directory, s.GetRequiredService<TimeProvider>()), persistAutoApproval);
}
