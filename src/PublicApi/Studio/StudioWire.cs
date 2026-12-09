using System;
using System.Globalization;
using System.Net.Http;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using MindbodyPublicApi.Core;
using MindbodyPublicApi.Core.Hooks;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>Wire-level facts about Mindbody that the SDK's serialisation cannot express.</summary>
public static class StudioWire
{
    /// <summary>
    /// Mindbody reads a request-body date-time as an instant only when it ends in <c>Z</c>; the SDK writes a body
    /// <c>DateTimeOffset</c> with a numeric offset (<c>+00:00</c>, <c>-08:00</c>), which Mindbody then misreads
    /// (a booking at a time the trainer is free is refused as "not available"). This per-call hook rewrites the one
    /// member to the <c>Z</c> form of the same instant.
    /// </summary>
    public static RequestOptions WithUtcZ(string member, DateTimeOffset instant)
    {
        var text = instant.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);
        return new RequestOptions
        {
            Hooks =
            [
                SdkHook.OnRequest(async (HttpRequestMessage request, HookContext context, CancellationToken ct) =>
                {
                    if (request.Content is null) return;
                    var body = await request.Content.ReadAsStringAsync(ct);
                    if (JsonNode.Parse(body) is not JsonObject json || !json.ContainsKey(member)) return;
                    json[member] = text;
                    request.Content = new StringContent(json.ToJsonString(), Encoding.UTF8, "application/json");
                }),
            ],
        };
    }
}
