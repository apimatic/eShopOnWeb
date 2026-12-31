using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

/// <summary>
/// Keeps this process within Maxio's limit of 4 concurrent API calls per site.
/// </summary>
internal sealed class MaxioConcurrencyHandler : DelegatingHandler
{
    private static readonly SemaphoreSlim Slots = new(4, 4);

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,
        CancellationToken cancellationToken)
    {
        await Slots.WaitAsync(cancellationToken);
        try
        {
            var response = await base.SendAsync(request, cancellationToken);
            await response.Content.LoadIntoBufferAsync();
            return response;
        }
        finally
        {
            Slots.Release();
        }
    }
}
