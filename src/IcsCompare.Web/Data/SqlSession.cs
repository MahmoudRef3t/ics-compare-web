using Microsoft.Data.SqlClient;

namespace IcsCompare.Web.Data;

/// <summary>
/// Every connection this app opens goes through here, so the session options are never left to the
/// server default. Reading a module that touches an indexed view, an index on a computed column or
/// a filtered index fails with "SELECT failed because the following SET options have incorrect
/// settings: 'ARITHABORT'" unless the session has the options the object was created under, and the
/// same options are required to apply a script that creates such an object.
///
/// The options are set as the first batch on the session, before any catalog query or definition is
/// read, and again on every connection because a pooled connection comes back with server defaults.
/// </summary>
public static class SqlSession
{
    /// <summary>The exact session options SQL Server requires for indexed views, computed-column
    /// indexes, filtered indexes, query notifications, XML methods and spatial indexes.</summary>
    public const string RequiredOptions =
        "SET ARITHABORT ON;\n" +
        "SET ANSI_NULLS ON;\n" +
        "SET ANSI_WARNINGS ON;\n" +
        "SET ANSI_PADDING ON;\n" +
        "SET QUOTED_IDENTIFIER ON;\n" +
        "SET CONCAT_NULL_YIELDS_NULL ON;\n" +
        "SET NUMERIC_ROUNDABORT OFF;";

    /// <summary>Opens the connection and puts the session into the required state.</summary>
    public static async Task<SqlConnection> OpenAsync(string connectionString, CancellationToken ct = default)
    {
        var conn = new SqlConnection(connectionString);
        try
        {
            await conn.OpenAsync(ct);
            await using var cmd = new SqlCommand(RequiredOptions, conn);
            await cmd.ExecuteNonQueryAsync(ct);
            return conn;
        }
        catch
        {
            await conn.DisposeAsync();
            throw;
        }
    }

    /// <summary>Prepends the options to a statement that must carry them in its own batch.</summary>
    public static string WithOptions(string sql) => RequiredOptions + "\n" + sql;
}
