using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using System.Web;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

/// <summary>
/// In-memory stand-in for a Maxio site, reproducing the behavior observed on a real sandbox: references are unique
/// forever, and a signup without a payment method is refused unless the subscription is invoiced.
/// </summary>
internal class FakeMaxioHandler : HttpMessageHandler
{
    private readonly object _lock = new();

    public List<JsonObject> Customers { get; } = new();
    public List<JsonObject> Subscriptions { get; } = new();
    public bool IsDown { get; set; }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        if (request.RequestUri!.Host != "maxio.test")
        {
            throw new InvalidOperationException("Tests must not reach a real billing site.");
        }

        var body = request.Content is null ? null : JsonNode.Parse(await request.Content.ReadAsStringAsync(cancellationToken));
        await Task.Delay(20, cancellationToken); // widens the race window between look-up and creation
        lock (_lock)
        {
            var (status, json) = IsDown ? (503, null) : Handle(request.Method.Method, request.RequestUri, body);
            return new HttpResponseMessage((HttpStatusCode)status) { Content = new StringContent(json?.ToJsonString() ?? "", Encoding.UTF8, "application/json") };
        }
    }

    private (int, JsonNode?) Handle(string method, Uri uri, JsonNode? body)
    {
        var reference = HttpUtility.ParseQueryString(uri.Query)["reference"];
        switch (method, uri.AbsolutePath)
        {
            case ("GET", "/site.json"):
                return (200, JsonNode.Parse("""{"site":{"currency":"USD","relationship_invoicing_enabled":true}}"""));
            case ("GET", "/product_families/handle:test-family/products.json"):
                return (200, new JsonArray(Product("test-pro", 29900, false), Product("test-card", 1000, true)));
            case ("GET", "/customers/lookup.json"):
                return Find(Customers, "customer", reference);
            case ("GET", "/subscriptions/lookup.json"):
                return Find(Subscriptions, "subscription", reference);
            case ("POST", "/customers.json"):
                return Create(Customers, "customer", body!["customer"]!.DeepClone().AsObject());
            case ("POST", "/subscriptions.json"):
                var subscription = body!["subscription"]!.DeepClone().AsObject();
                if ((string?)subscription["payment_collection_method"] != "remittance")
                {
                    return (422, JsonNode.Parse("""{"errors":["No payment method was on file for the $299.00 balance"]}"""));
                }
                subscription["state"] = "active";
                subscription["currency"] = "USD";
                subscription["product_price_in_cents"] = 29900;
                subscription["next_assessment_at"] = "2027-01-31T16:44:21+05:00";
                subscription["product"] = Product((string)subscription["product_handle"]!, 29900, false)["product"]!.DeepClone();
                return Create(Subscriptions, "subscription", subscription);
            case ("GET", var path) when path.StartsWith("/customers/") && path.EndsWith("/subscriptions.json"):
                var customerId = long.Parse(path.Split('/')[2]);
                return (200, new JsonArray(Subscriptions.Where(s => (long)s["customer_id"]! == customerId)
                    .Select(s => (JsonNode)new JsonObject { ["subscription"] = s.DeepClone() }).ToArray()));
            default:
                return (404, null);
        }
    }

    private static JsonObject Product(string handle, long price, bool requiresCard) => new()
    {
        ["product"] = new JsonObject { ["handle"] = handle, ["name"] = handle, ["price_in_cents"] = price, ["interval"] = 1, ["interval_unit"] = "month", ["require_credit_card"] = requiresCard }
    };

    private static (int, JsonNode?) Find(List<JsonObject> records, string name, string? reference)
    {
        var record = records.SingleOrDefault(r => (string)r["reference"]! == reference);
        return record is null ? (404, null) : (200, new JsonObject { [name] = record.DeepClone() });
    }

    private static (int, JsonNode?) Create(List<JsonObject> records, string name, JsonObject record)
    {
        if (records.Any(r => (string)r["reference"]! == (string)record["reference"]!))
        {
            return (422, JsonNode.Parse("""{"errors":["Reference: must be unique - that value has been taken."]}"""));
        }

        record["id"] = 1000L + records.Count;
        records.Add(JsonNode.Parse(record.ToJsonString())!.AsObject());
        return (201, new JsonObject { [name] = record });
    }
}
