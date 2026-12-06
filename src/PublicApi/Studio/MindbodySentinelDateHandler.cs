using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>
/// The studio marks "no date" as 0001-01-01T00:00:00 (no offset). The SDK stamps offset-less times with the
/// server's own offset, and on a server east of UTC that sentinel falls before DateTimeOffset.MinValue, so the
/// whole 2xx body (a class, its visits) fails to deserialize and the call looks as if it failed. Moving the
/// sentinel one day forward keeps it "no date" in practice and is valid at any offset.
/// </summary>
public sealed class MindbodySentinelDateHandler : DelegatingHandler
{
    private const string Sentinel = "\"0001-01-01T00:00:00";
    private const string Replacement = "\"0001-01-02T00:00:00";

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var response = await base.SendAsync(request, cancellationToken);
        var content = response.Content;
        if (content.Headers.ContentType?.MediaType?.Contains("json") != true)
            return response;

        var text = await content.ReadAsStringAsync(cancellationToken);
        if (!text.Contains(Sentinel))
        {
            // rebuild: the body was consumed
            Rebuild(response, content, text);
            return response;
        }
        Rebuild(response, content, text.Replace(Sentinel, Replacement));
        return response;
    }

    private static void Rebuild(HttpResponseMessage response, HttpContent old, string text)
    {
        var fresh = new StringContent(text, Encoding.UTF8, old.Headers.ContentType!);
        foreach (var h in old.Headers)
        {
            if (string.Equals(h.Key, "Content-Type", System.StringComparison.OrdinalIgnoreCase)
                || string.Equals(h.Key, "Content-Length", System.StringComparison.OrdinalIgnoreCase))
                continue;
            fresh.Headers.TryAddWithoutValidation(h.Key, h.Value);
        }
        response.Content = fresh;
    }
}
