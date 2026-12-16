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
        await using var conn = new SqlConnection(connectionString);
        await conn.OpenAsync(ct);
        const string sql = @"
SELECT
    CONVERT(nvarchar(20), SERVERPROPERTY('ProductVersion')),
    CONVERT(nvarchar(20), SERVERPROPERTY('ProductMajorVersion')),
    CONVERT(nvarchar(128), SERVERPROPERTY('Collation')),
    CONVERT(nvarchar(128), SERVERPROPERTY('Edition')),
    DB_NAME()";
        SqlGuard.AssertReadOnly(sql);
        await using var cmd = new SqlCommand(sql, conn);
        await using var r = await cmd.ExecuteReaderAsync(ct);
        if (!await r.ReadAsync(ct)) throw new InvalidOperationException("The server returned no properties.");
        var version = Text(r, 0);
        var major = Int(Text(r, 1)) ?? Int(version.Split('.').FirstOrDefault()) ?? 0;
        return new ServerInfo(version, Text(r, 4), Text(r, 2), Text(r, 3), major);
    }

    public static async Task<List<DatabaseEntry>> ListDatabasesAsync(string connectionString, bool includeSystem = false, CancellationToken ct = default)
    {
        await using var conn = new SqlConnection(connectionString);
        await conn.OpenAsync(ct);
        const string sql = @"
SELECT d.name,
       CONVERT(nvarchar(60), d.state_desc),
       CONVERT(nvarchar(60), d.recovery_model_desc),
       d.compatibility_level,
       CONVERT(nvarchar(19), d.create_date, 120),
       CASE WHEN d.database_id <= 4 THEN 1 ELSE 0 END
FROM sys.databases d
WHERE HAS_DBACCESS(d.name) = 1
  AND (@includeSystem = 1 OR d.database_id > 4)
ORDER BY CASE WHEN d.database_id <= 4 THEN 1 ELSE 0 END, d.name";
        SqlGuard.AssertReadOnly(sql);
        await using var cmd = new SqlCommand(sql, conn);
        cmd.Parameters.AddWithValue("@includeSystem", includeSystem ? 1 : 0);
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

    private static string Text(SqlDataReader r, int i) => r.IsDBNull(i) ? "" : Convert.ToString(r.GetValue(i)) ?? "";

    private static int? Int(string? s) => int.TryParse(s, out var v) ? v : null;
}
