namespace Keydral.Storage.Repositories;

/// <summary>
/// A new secret was not saved, because another secret that is not deleted already has its name.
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
