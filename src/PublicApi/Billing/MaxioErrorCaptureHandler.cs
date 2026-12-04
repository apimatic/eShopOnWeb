using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>Records the body of a non-2xx Maxio response so the error detail can reach the caller.</summary>
public sealed class MaxioErrorCaptureHandler : DelegatingHandler
{
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var response = await base.SendAsync(request, cancellationToken);
        var holder = MaxioErrorBody.Current.Value;
        if (holder is not null && !response.IsSuccessStatusCode && response.Content is not null)
        {
            await response.Content.LoadIntoBufferAsync();
            holder.Body = await response.Content.ReadAsStringAsync(cancellationToken);
        }
        return response;
    }
}
