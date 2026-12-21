using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.Infrastructure.Services;

/// <summary>
/// Thin HTTP boundary to the Maxio Advanced Billing API. Owns authentication,
/// base address selection, JSON parsing and provider error translation.
/// </summary>
public interface IMaxioClient
{
    Task<JsonElement> GetAsync(string relativePath, CancellationToken cancellationToken = default);

    Task<JsonElement> PostAsync(string relativePath, object payload, CancellationToken cancellationToken = default);
}
