using Microsoft.Data.SqlClient;

namespace IcsCompare.Web.Data;

public sealed record ConnectionError(string Field, string Message, string ServerMessage);

/// <summary>Maps a SQL Server failure to the field that caused it and a sentence a person can act on.</summary>
public static class SqlErrors
{
    public static ConnectionError Map(Exception ex)
    {
        var text = ex.Message;
        var inner = ex.InnerException?.Message ?? "";
        var combined = (text + " " + inner).ToLowerInvariant();

        if (ex is SqlException sql)
        {
            switch (sql.Number)
            {
                case 18456:
                    return new ConnectionError("password", "The user name or password is not correct.", text);
                case 4060:
                    return new ConnectionError("database", "That database cannot be opened with this login, or it does not exist.", text);
                case 40615:
                case 40532:
                    return new ConnectionError("server", "The server refused this login for this network address.", text);
                case 53:
                case 40:
                case 2:
                case -1:
                case 11001:
                    return new ConnectionError("server", "The server could not be reached. Check the name, the instance and the port.", text);
                case 233:
                case 10054:
                case 10060:
                    return new ConnectionError("server", "The connection was closed by the server or by a firewall.", text);
                case -2:
                    return new ConnectionError("server", "The server did not answer in time.", text);
                case 18452:
                    return new ConnectionError("auth", "This login is not trusted by this server. Use SQL Server authentication.", text);
                case 17142:
                    return new ConnectionError("server", "The server has been paused or shut down.", text);
            }
        }

        if (combined.Contains("certificate") || combined.Contains("ssl") || combined.Contains("tls"))
            return new ConnectionError("server", "The certificate could not be verified. Turn on trust server certificate only if you know this server.", text);
        if (combined.Contains("login failed"))
            return new ConnectionError("password", "The user name or password is not correct.", text);
        if (combined.Contains("network-related") || combined.Contains("could not open a connection") || combined.Contains("server was not found"))
            return new ConnectionError("server", "The server could not be reached. Check the name, the instance and the port.", text);
        if (combined.Contains("timeout") || combined.Contains("timed out"))
            return new ConnectionError("server", "The server did not answer in time.", text);

        return new ConnectionError("server", text, text);
    }
}
