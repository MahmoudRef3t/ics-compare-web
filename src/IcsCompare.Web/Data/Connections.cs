using Microsoft.Data.SqlClient;

namespace IcsCompare.Web.Data;

/// <summary>One thing missing from the card, named so the screen can put it beside its field.</summary>
public sealed record FieldProblem(string Field, string Message);

/// <summary>Thrown when the card is incomplete: carries the field, never a stack trace.</summary>
public sealed class CardIncompleteException : Exception
{
    public CardIncompleteException(string field, string message) : base(message) { Field = field; }
    public string Field { get; }
}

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

    /// <summary>Which side this connection belongs to: "src" or "tgt". A saved password is kept per side.</summary>
    public string Side { get; set; } = "src";

    /// <summary>
    /// Which side's saved password to use when the password field carries the stored marker. The
    /// target usually points at the same server and login as the source, so it borrows the source's
    /// saved password instead of asking for the same password twice.
    /// </summary>
    public string? PasswordSide { get; set; }

    /// <summary>The first thing missing, in the order a person fills the card: server, then the
    /// credentials when SQL authentication is chosen. Null when the card is complete.</summary>
    public FieldProblem? FirstProblem(bool probing)
    {
        if (string.IsNullOrWhiteSpace(Server)) return new FieldProblem("server", "Enter the server name, for example SRV-SQL01 or SRV-SQL01\\ICS.");
        if (!probing && string.IsNullOrWhiteSpace(Database)) return new FieldProblem("database", "Choose a database on this side.");
        if (!UseWindowsAuth)
        {
            if (string.IsNullOrWhiteSpace(UserName)) return new FieldProblem("user", "Enter the SQL login, for example sa.");
            if (string.IsNullOrEmpty(Password)) return new FieldProblem("password", "Enter the password for this login.");
        }
        return null;
    }

    public string Build()
    {
        var problem = FirstProblem(false);
        if (problem != null) throw new CardIncompleteException(problem.Field, problem.Message);
        if (string.IsNullOrWhiteSpace(Database)) throw new CardIncompleteException("database", "Choose a database on this side.");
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
            b.UserID = UserName.Trim();
            b.Password = Password;
        }
        return b.ConnectionString;
    }

    /// <summary>What may be shown on screen and put in a report: never the password.</summary>
    public string Describe() => Server + " / " + Database;
}
