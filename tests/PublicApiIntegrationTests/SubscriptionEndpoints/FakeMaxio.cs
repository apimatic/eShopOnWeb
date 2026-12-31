using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

/// <summary>
/// In-memory stand-in for the Maxio API, reproducing the behaviour observed on a sandbox site: unique
/// references, 422 error lists, and refusing "automatic" collection without a payment method.
/// </summary>
public class FakeMaxio : HttpMessageHandler
{
    public const string BASE_PATH = "/billing/v1";

    private readonly object _lock = new();
    private readonly List<JsonObject> _customers = new();
    private readonly List<JsonObject> _subscriptions = new();

    public ConcurrentQueue<HttpRequestMessage> Requests { get; } = new();
    public ConcurrentQueue<JsonObject> Bodies { get; } = new();

    /// <summary>Lets a test answer a request itself; return null to fall through to the normal behaviour.</summary>
    public Func<HttpRequestMessage, HttpResponseMessage?> Intercept { get; set; } = _ => null;

    public int CustomerCount { get { lock (_lock) { return _customers.Count; } } }
    public int SubscriptionCount { get { lock (_lock) { return _subscriptions.Count; } } }

    public void CancelAll()
    {
        lock (_lock)
        {
            _subscriptions.ForEach(s => s["state"] = "canceled");
        }
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        Requests.Enqueue(request);
        var body = request.Content is null ? null : JsonNode.Parse(await request.Content.ReadAsStringAsync(cancellationToken))!.AsObject();
        if (body is not null)
        {
            Bodies.Enqueue(body);
        }

        await Task.Delay(20, cancellationToken);
        return Intercept(request) ?? Handle(request, body);
    }

    private HttpResponseMessage Handle(HttpRequestMessage request, JsonObject? body)
    {
        var path = request.RequestUri!.AbsolutePath;
        if (!path.StartsWith(BASE_PATH + "/"))
        {
            return Respond(HttpStatusCode.NotFound);
        }

        path = Uri.UnescapeDataString(path[BASE_PATH.Length..]);
        var reference = Uri.UnescapeDataString(request.RequestUri.Query.Replace("?reference=", ""));
        lock (_lock)
        {
            switch (request.Method.Method, path)
            {
                case ("GET", "/site.json"):
                    return Respond(HttpStatusCode.OK, new JsonObject { ["site"] = new JsonObject { ["currency"] = "EUR" } });
                case ("GET", "/product_families/handle:test-family/products.json"):
                    return Respond(HttpStatusCode.OK, new JsonArray(Product("pro", 29900), Product("basic", 2950), Product("card", 100, requireCard: true)));
                case ("GET", "/customers/lookup.json"):
                    return Find(_customers, "customer", reference);
                case ("GET", "/subscriptions/lookup.json"):
                    return Find(_subscriptions, "subscription", reference);
                case ("POST", "/customers.json"):
                    return Create(_customers, "customer", body!, _ => { });
                case ("POST", "/subscriptions.json"):
                    if ((string?)body!["subscription"]!["payment_collection_method"] != "remittance")
                    {
                        return Errors("No payment method was on file for the $299.00 balance");
                    }
                    return Create(_subscriptions, "subscription", body, s =>
                    {
                        s["state"] = "active";
                        s["currency"] = "EUR";
                        s["product_price_in_cents"] = 29900;
                        s["next_assessment_at"] = "2027-02-01T02:43:29+05:00";
                        s["product"] = Product((string)s["product_handle"]!, 29900)["product"]!.DeepClone();
                    });
            }

            var customer = _customers.FirstOrDefault(c => path == $"/customers/{c["id"]}/subscriptions.json");
            return customer is null
                ? Respond(HttpStatusCode.NotFound)
                : Respond(HttpStatusCode.OK, new JsonArray(_subscriptions
                    .Where(s => (long)s["customer_id"]! == (long)customer["id"]!)
                    .Select(s => (JsonNode)new JsonObject { ["subscription"] = s.DeepClone() }).ToArray()));
        }
    }

    private static HttpResponseMessage Find(List<JsonObject> records, string root, string reference)
    {
        var found = records.FirstOrDefault(r => (string?)r["reference"] == reference);
        return found is null ? Respond(HttpStatusCode.NotFound) : Respond(HttpStatusCode.OK, new JsonObject { [root] = found.DeepClone() });
    }

    private static HttpResponseMessage Create(List<JsonObject> records, string root, JsonObject body, Action<JsonObject> complete)
    {
        var record = body[root]!.DeepClone().AsObject();
        if (records.Any(r => (string?)r["reference"] == (string?)record["reference"]))
        {
            return Errors("Reference: must be unique - that value has been taken.");
        }

        record["id"] = (long)(records.Count + 1001);
        complete(record);
        records.Add(record);
        return Respond(HttpStatusCode.Created, new JsonObject { [root] = record.DeepClone() });
    }

    private static JsonObject Product(string handle, long cents, bool requireCard = false) => new()
    {
        ["product"] = new JsonObject
        {
            ["id"] = 1, ["name"] = handle + " plan", ["handle"] = handle, ["description"] = null, ["price_in_cents"] = cents,
            ["interval"] = 1, ["interval_unit"] = "month", ["require_credit_card"] = requireCard, ["archived_at"] = null
        }
    };

    private static HttpResponseMessage Errors(string error)
        => Respond(HttpStatusCode.UnprocessableEntity, new JsonObject { ["errors"] = new JsonArray(error) });

    public static HttpResponseMessage Respond(HttpStatusCode status, JsonNode? body = null)
        => new(status) { Content = new StringContent(body?.ToJsonString() ?? "", Encoding.UTF8, "application/json") };
}
