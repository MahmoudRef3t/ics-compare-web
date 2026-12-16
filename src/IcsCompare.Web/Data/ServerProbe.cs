using Microsoft.Data.SqlClient;

namespace IcsCompare.Web.Data;

public sealed record ServerInfo(string Version, string Database, string Collation, string Edition, int MajorVersion);

public sealed record DatabaseEntry(string Name, string State, string Recovery, int Compatibility, string Created, bool System);

/// <summary>
/// Everything the connect screen reads from a server lives here, so it is exercised in one place
/// and every column is read DBNull-safe. A nullable server value must never become an exception.
/// </summary>
public static class ServerProbe
{
    public static async Task<ServerInfo> ProbeAsync(string connectionString, CancellationToken ct = default)
    {
        await using var conn = await SqlSession.OpenAsync(connectionString, ct);
        const string sql = @"
SELECT
    CONVERT(nvarchar(20), SERVERPROPERTY('ProductVersion')),
    CONVERT(nvarchar(128), SERVERPROPERTY('Collation')),
    CONVERT(nvarchar(128), SERVERPROPERTY('Edition')),
    DB_NAME()";
        SqlGuard.AssertReadOnly(sql);
        await using var cmd = new SqlCommand(sql, conn);
        await using var r = await cmd.ExecuteReaderAsync(ct);
        if (!await r.ReadAsync(ct)) throw new InvalidOperationException("The server returned no properties.");
        // ProductMajorVersion is a 2012+ property, so the major always comes from ProductVersion.
        var version = Text(r, 0);
        var major = Int(version.Split('.').FirstOrDefault()) ?? 0;
        return new ServerInfo(version, Text(r, 3), Text(r, 1), Text(r, 2), major);
    }

    public static async Task<List<DatabaseEntry>> ListDatabasesAsync(string connectionString, CancellationToken ct = default)
    {
        await using var conn = await SqlSession.OpenAsync(connectionString, ct);
        const string sql = @"
SELECT d.name,
       CONVERT(nvarchar(60), d.state_desc),
       CONVERT(nvarchar(60), d.recovery_model_desc),
       d.compatibility_level,
       CONVERT(nvarchar(19), d.create_date, 120),
       CASE WHEN d.database_id <= 4 THEN 1 ELSE 0 END
FROM sys.databases d
WHERE HAS_DBACCESS(d.name) = 1
  AND d.database_id > 4
  AND d.name NOT IN ('master', 'model', 'msdb', 'tempdb')
ORDER BY d.name";
        SqlGuard.AssertReadOnly(sql);
        await using var cmd = new SqlCommand(sql, conn);
        var list = new List<DatabaseEntry>();
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct))
        {
            list.Add(new DatabaseEntry(
                Text(r, 0),
                Text(r, 1),
                Text(r, 2),
                Int(Text(r, 3)) ?? 0,
                Text(r, 4),
                (Int(Text(r, 5)) ?? 0) == 1));
        }
        return list;
    }

    /// <summary>
    /// Size of each database in megabytes. Read from the database's own sys.database_files, so it
    /// needs no server-level permission and works on 2008. A database that cannot be opened (offline,
    /// no access, mid-restore) simply has no size on this screen instead of failing the list.
    /// </summary>
    public static async Task<Dictionary<string, long>> SizesAsync(
        string connectionString, IEnumerable<string> names, CancellationToken ct = default)
    {
        var sizes = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        await using var conn = await SqlSession.OpenAsync(connectionString, ct);
        const string sql = "SELECT SUM(CAST(size AS bigint)) * 8 / 1024 FROM sys.database_files";
        foreach (var name in names)
        {
            if (string.IsNullOrWhiteSpace(name)) continue;
            // the name comes from the server, and it is still quoted before it goes into USE
            var quoted = "[" + name.Replace("]", "]]") + "]";
            try
            {
                await using (var use = new SqlCommand("USE " + quoted + ";", conn) { CommandTimeout = 5 })
                    await use.ExecuteNonQueryAsync(ct);
                SqlGuard.AssertReadOnly(sql);
                await using var cmd = new SqlCommand(sql, conn) { CommandTimeout = 5 };
                var v = await cmd.ExecuteScalarAsync(ct);
                if (v != null && v != DBNull.Value) sizes[name] = Convert.ToInt64(v);
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception)
            {
                // no size for this one; the row still lists and still selects
            }
        }
        return sizes;
    }

    private static string Text(SqlDataReader r, int i) => r.IsDBNull(i) ? "" : Convert.ToString(r.GetValue(i)) ?? "";

    private static int? Int(string? s) => int.TryParse(s, out var v) ? v : null;
}
