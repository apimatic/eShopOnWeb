using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.Infrastructure.Integrations.Maxio;

/// <summary>
/// Thin HTTP boundary in front of the Maxio Advanced Billing API. Kept separate from the
/// subscription orchestration so it can be substituted in tests.
/// </summary>
public interface IMaxioApiClient
{
    /// <summary>GETs a resource; returns null when Maxio answers 404 Not Found.</summary>
    Task<T?> TryGetAsync<T>(string path, CancellationToken cancellationToken = default) where T : class;

    /// <summary>GETs a resource and throws <see cref="ApplicationCore.Exceptions.MaxioApiException"/> on failure.</summary>
    Task<T> GetAsync<T>(string path, CancellationToken cancellationToken = default) where T : class;

    /// <summary>POSTs a JSON body and deserializes the response.</summary>
    Task<T> PostAsync<T>(string path, object body, CancellationToken cancellationToken = default) where T : class;
}
