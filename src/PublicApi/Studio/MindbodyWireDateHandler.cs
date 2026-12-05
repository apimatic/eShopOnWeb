using System;
using System.Globalization;
using System.Net.Http;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>
/// The studio reads a request date-time correctly only as UTC text ending in <c>Z</c> (or without an offset); text
/// with a numeric offset such as <c>+00:00</c> - which is how the SDK's JSON writer spells a <c>DateTimeOffset</c> in a
/// body - is read as the wrong moment and the booking is refused. This handler rewrites those body members to UTC
/// <c>Z</c> text, the same moment, on the way out.
/// </summary>
public class MindbodyWireDateHandler : DelegatingHandler
{
    private static readonly string[] DateMembers = { "StartDateTime", "EndDateTime", "BirthDate" };

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        if (request.Content != null && request.Content.Headers.ContentType?.MediaType == "application/json")
        {
            var text = await request.Content.ReadAsStringAsync(cancellationToken);
            if (JsonNode.Parse(text) is JsonObject body && Rewrite(body))
            {
                request.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
            }
        }
        return await base.SendAsync(request, cancellationToken);
    }

    private static bool Rewrite(JsonObject body)
    {
        var changed = false;
        foreach (var member in DateMembers)
        {
            if (body[member] is JsonValue value && value.TryGetValue<string>(out var s) &&
                DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.None, out var moment) && !s.EndsWith('Z'))
            {
                body[member] = moment.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);
                changed = true;
            }
        }
        return changed;
    }
}
