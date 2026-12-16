using Microsoft.Data.SqlClient;

namespace IcsCompare.Web.Data;

/// <summary>
/// Connection details entered by the user for one session.
/// They are held in memory only: never written to disk, never logged, never put in a URL.
/// </summary>
public sealed class ConnectionRequest
{
    public string Server { get; set; } = "";
    public string Database { get; set; } = "";
    public bool UseWindowsAuth { get; set; }
    public string UserName { get; set; } = "";
    public string Password { get; set; } = "";
    public bool TrustServerCertificate { get; set; } = true;
    public bool Encrypt { get; set; } = true;
    public bool Remember { get; set; } = true;
    public bool IncludeSystem { get; set; }

    /// <summary>Which side this connection belongs to: "src" or "tgt". A saved password is kept per side.</summary>
    public string Side { get; set; } = "src";

    public string Build()
    {
        if (string.IsNullOrWhiteSpace(Server)) throw new ArgumentException("Server is required.");
        if (string.IsNullOrWhiteSpace(Database)) throw new ArgumentException("Database is required.");
        var b = new SqlConnectionStringBuilder
        {
            DataSource = Server.Trim(),
            InitialCatalog = Database.Trim(),
            TrustServerCertificate = TrustServerCertificate,
            Encrypt = Encrypt ? SqlConnectionEncryptOption.Mandatory : SqlConnectionEncryptOption.Optional,
            ConnectTimeout = 15,
            ApplicationName = "Schema Compare",
            Pooling = false
        };
        if (UseWindowsAuth)
        {
            b.IntegratedSecurity = true;
        }
        else
        {
            if (string.IsNullOrWhiteSpace(UserName)) throw new ArgumentException("User name is required for SQL authentication.");
            b.UserID = UserName.Trim();
            b.Password = Password;
        }
        return b.ConnectionString;
    }

    /// <summary>What may be shown on screen and put in a report: never the password.</summary>
    public string Describe() => Server + " / " + Database;
}
