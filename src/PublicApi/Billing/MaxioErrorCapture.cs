using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>Holds the body of the last non-success Maxio answer of the current call.</summary>
public sealed class MaxioErrorBox
{
    public static readonly AsyncLocal<MaxioErrorBox?> Current = new();
    public string? Body { get; set; }
}

/// <summary>
/// Copies the body of a non-success answer into the current call's <see cref="MaxioErrorBox"/>
/// so Maxio's own reason can be handed back to the caller whatever typed error the SDK builds.
/// </summary>
public sealed class MaxioErrorCaptureHandler : DelegatingHandler
{
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var response = await base.SendAsync(request, cancellationToken);
        var box = MaxioErrorBox.Current.Value;
        if (!response.IsSuccessStatusCode && box is not null && response.Content is not null)
        {
            await response.Content.LoadIntoBufferAsync();
            box.Body = await response.Content.ReadAsStringAsync(cancellationToken);
        }
        return response;
    }
}
