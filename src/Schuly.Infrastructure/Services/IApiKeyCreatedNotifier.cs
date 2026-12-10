namespace Schuly.Infrastructure.Services
{
    /// <summary>Tells the owner of an account that a new API key was created on it, so an unexpected key does not go unnoticed. Carries the key's name and expiry, never the key.</summary>
    public interface IApiKeyCreatedNotifier
    {
        Task SendAsync(string email, string keyName, DateTime? expiresAt, CancellationToken cancellationToken);
    }
}
