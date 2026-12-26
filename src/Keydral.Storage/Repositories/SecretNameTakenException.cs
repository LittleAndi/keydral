namespace Keydral.Storage.Repositories;

/// <summary>
/// A new secret was not saved, because another secret already has its name. That secret can be deleted.
/// </summary>
public sealed class SecretNameTakenException : Exception
{
    /// <summary>
    /// Constructor.
    /// </summary>
    public SecretNameTakenException(Exception innerException)
        : base("Another secret already has this name", innerException)
    {
    }
}
