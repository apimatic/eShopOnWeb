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

/// <summary>Answers the billing calls in memory, so these tests never leave the machine.</summary>
public class FakeMaxio : HttpMessageHandler
{
    private readonly object _gate = new();
    private long _nextId = 100;

    public List<JsonObject> Customers { get; } = new();
    public List<JsonObject> Subscriptions { get; } = new();

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,
        CancellationToken cancellationToken)
    {
        var path = request.RequestUri!.AbsolutePath;
        var reference = HttpUtility.ParseQueryString(request.RequestUri.Query)["reference"];
        var body = request.Content is null ? null : JsonNode.Parse(await request.Content.ReadAsStringAsync(cancellationToken));
        await Task.Delay(20, cancellationToken);

        lock (_gate)
        {
            if (path.EndsWith("/products.json"))
            {
                return Json(HttpStatusCode.OK, new JsonArray(
                    Product("pro", 29900, false), Product("basic", 2900, false), Product("card-only", 999, true)));
            }

            if (path == "/customers/lookup.json") return Lookup(Customers, reference, "customer");
            if (path == "/subscriptions/lookup.json") return Lookup(Subscriptions, reference, "subscription");

            if (path == "/customers.json")
            {
                var customer = body!["customer"]!;
                if (Customers.Any(c => (string?)c["reference"] == (string?)customer["reference"])) return Taken();

                var created = (JsonObject)customer.DeepClone();
                created["id"] = ++_nextId;
                Customers.Add(created);
                return Json(HttpStatusCode.Created, new JsonObject { ["customer"] = created.DeepClone() });
            }

            if (path == "/subscriptions.json")
            {
                var subscription = body!["subscription"]!;
                if (Subscriptions.Any(s => (string?)s["reference"] == (string?)subscription["reference"])) return Taken();

                var handle = (string)subscription["product_handle"]!;
                var product = Product(handle, handle == "pro" ? 29900 : 2900, false)["product"]!.DeepClone();
                var created = new JsonObject
                {
                    ["id"] = ++_nextId,
                    ["state"] = "active",
                    ["reference"] = (string?)subscription["reference"],
                    ["currency"] = "USD",
                    ["product_price_in_cents"] = (long)product["price_in_cents"]!,
                    ["created_at"] = DateTimeOffset.UtcNow.ToString("O"),
                    ["next_assessment_at"] = DateTimeOffset.UtcNow.AddMonths(1).ToString("O"),
                    ["customer"] = new JsonObject { ["id"] = (long)subscription["customer_id"]! },
                    ["product"] = product
                };
                Subscriptions.Add(created);
                return Json(HttpStatusCode.Created, new JsonObject { ["subscription"] = created.DeepClone() });
            }

            var segments = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
            if (segments is ["customers", var id, "subscriptions.json"])
            {
                return Json(HttpStatusCode.OK, new JsonArray(Subscriptions
                    .Where(s => (long)s["customer"]!["id"]! == long.Parse(id))
                    .Select(s => (JsonNode)new JsonObject { ["subscription"] = s.DeepClone() })
                    .ToArray()));
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        }
    }

    private static JsonObject Product(string handle, long price, bool requiresCard) => new()
    {
        ["product"] = new JsonObject
        {
            ["handle"] = handle,
            ["name"] = handle,
            ["price_in_cents"] = price,
            ["interval"] = 1,
            ["interval_unit"] = "month",
            ["require_credit_card"] = requiresCard,
            ["product_family"] = new JsonObject { ["handle"] = "test-plans" }
        }
    };

    private static HttpResponseMessage Lookup(List<JsonObject> records, string? reference, string root)
    {
        var found = records.FirstOrDefault(r => (string?)r["reference"] == reference);
        return found is null
            ? new HttpResponseMessage(HttpStatusCode.NotFound)
            : Json(HttpStatusCode.OK, new JsonObject { [root] = found.DeepClone() });
    }

    private static HttpResponseMessage Taken() => Json(HttpStatusCode.UnprocessableEntity,
        new JsonObject { ["errors"] = new JsonArray("Reference: must be unique - that value has been taken.") });

    private static HttpResponseMessage Json(HttpStatusCode status, JsonNode body) => new(status)
    {
        Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json")
    };
}
