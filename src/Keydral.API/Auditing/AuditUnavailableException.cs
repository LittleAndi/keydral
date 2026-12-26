namespace Keydral.API.Auditing;

/// <summary>
/// The audit log did not accept an entry that the request depends on, so the request must not be carried out.
/// </summary>
public sealed class AuditUnavailableException : Exception
{
    public AuditUnavailableException(Exception innerException)
        : base("The audit log is unavailable", innerException)
    {
    }
}
