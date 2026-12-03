using System.Net.Http;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>
/// The SDK writes a body date-time that carries a zero offset as <c>...+00:00</c>, which the studio system reads
/// as the site's local wall-clock time rather than as UTC; the <c>...Z</c> form is read as the UTC instant it is.
/// Every date-time this app sends is a real instant, so the zero-offset form is rewritten to <c>Z</c> on the way out.
/// </summary>
public sealed class MindbodyDateTimeHandler : DelegatingHandler
{
    private static readonly Regex ZeroOffset = new(
        "(\"(?:Start|End)DateTime\"\\s*:\\s*\"\\d{4}-\\d{2}-\\d{2}T\\d{2}:\\d{2}:\\d{2}(?:\\.\\d+)?)\\+00:00\"",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        if (request.Method == HttpMethod.Post && request.Content is { } content &&
            content.Headers.ContentType?.MediaType == "application/json")
        {
            var json = await content.ReadAsStringAsync(cancellationToken);
            var fixedJson = ZeroOffset.Replace(json, "$1Z\"");
            if (!ReferenceEquals(json, fixedJson) && fixedJson != json)
            {
                var replacement = new StringContent(fixedJson, Encoding.UTF8, "application/json");
                foreach (var header in content.Headers)
                {
                    if (!replacement.Headers.Contains(header.Key) && header.Key != "Content-Length")
                        replacement.Headers.TryAddWithoutValidation(header.Key, header.Value);
                }
                request.Content = replacement;
            }
        }
        return await base.SendAsync(request, cancellationToken);
    }
}
