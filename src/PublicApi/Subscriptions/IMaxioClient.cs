namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

/// <summary>
/// Thin HTTP gateway to the Maxio Billing API. Handles authentication, base address,
/// pagination-friendly paths, duplicate prevention tokens and documented 429 back-off.
/// </summary>
public interface IMaxioClient
{
    /// <summary>GET a resource; returns null when Maxio responds with 404 Not Found.</summary>
    Task<T?> GetAsync<T>(string path, CancellationToken cancellationToken) where T : class;

    /// <summary>POST a JSON body, optionally carrying a uniqueness token (see duplicate-prevention docs).</summary>
    Task<T> PostAsync<T>(string path, object body, string uniquenessToken, CancellationToken cancellationToken) where T : class;
}
