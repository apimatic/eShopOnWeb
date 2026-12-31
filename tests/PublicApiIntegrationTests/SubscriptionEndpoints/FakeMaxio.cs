using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using System.Web;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

/// <summary>A stateful stand-in for the Maxio API, mimicking behavior observed on a sandbox site.</summary>
internal class FakeMaxio : HttpMessageHandler
{
    private const string Family = "/product_families/handle:test-family/products.json";
    private readonly object _lock = new();

    public List<JsonObject> Customers { get; } = new();
    public List<JsonObject> Subscriptions { get; } = new();
    public bool IsDown { get; set; }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var body = request.Content is null ? null : JsonNode.Parse(await request.Content.ReadAsStringAsync(cancellationToken));
        await Task.Delay(5, cancellationToken); // Lets concurrent requests interleave.
        lock (_lock)
        {
            var (status, content) = IsDown ? (HttpStatusCode.ServiceUnavailable, "") : Respond(request, body);
            return new HttpResponseMessage(status) { RequestMessage = request, Content = new StringContent(content, Encoding.UTF8, "application/json") };
        }
    }

    private (HttpStatusCode, string) Respond(HttpRequestMessage request, JsonNode? body)
    {
        var path = request.RequestUri!.AbsolutePath;
        var reference = HttpUtility.ParseQueryString(request.RequestUri.Query)["reference"];

        return (request.Method.Method, path) switch
        {
            ("GET", "/site.json") => Ok(new { site = new { currency = "USD", relationship_invoicing_enabled = true } }),
            ("GET", Family) => Ok(new[] { new { product = Product("pro", 29900, false) }, new { product = Product("basic", 2900, false) }, new { product = Product("card-only", 100, true) } }),
            ("GET", "/customers/lookup.json") => Lookup("customer", Customers, reference),
            ("GET", "/subscriptions/lookup.json") => Lookup("subscription", Subscriptions, reference),
            ("GET", _) when path.EndsWith("/subscriptions.json") => Ok(Subscriptions
                .Where(s => path == $"/customers/{s["customer_id"]}/subscriptions.json").Select(s => new { subscription = s })),
            ("POST", "/customers.json") => Create("customer", Customers, body!),
            ("POST", "/subscriptions.json") => Create("subscription", Subscriptions, body!),
            _ => (HttpStatusCode.NotFound, "")
        };
    }

    private static object Product(string handle, int cents, bool requireCard) => new
    {
        name = $"{handle} plan", handle, price_in_cents = cents, interval = 1, interval_unit = "month", require_credit_card = requireCard
    };

    private static (HttpStatusCode, string) Lookup(string name, List<JsonObject> records, string? reference)
    {
        var match = records.FirstOrDefault(r => (string?)r["reference"] == reference);
        return match is null ? (HttpStatusCode.NotFound, "") : Ok(new Dictionary<string, object> { [name] = match });
    }

    private static (HttpStatusCode, string) Create(string name, List<JsonObject> records, JsonNode body)
    {
        var record = JsonNode.Parse(body[name]!.ToJsonString())!.AsObject();
        if (records.Any(r => (string?)r["reference"] == (string?)record["reference"]))
        {
            return (HttpStatusCode.UnprocessableEntity, """{"errors":["Reference: must be unique - that value has been taken."]}""");
        }

        record["id"] = 1000 + records.Count;
        if (name == "subscription")
        {
            record["state"] = "active";
            record["currency"] = "USD";
            record["product_price_in_cents"] = 29900;
            record["next_assessment_at"] = "2027-02-01T00:00:00Z";
            record["product"] = JsonSerializer.SerializeToNode(Product((string)record["product_handle"]!, 29900, false));
        }
        records.Add(record);
        return (HttpStatusCode.Created, JsonSerializer.Serialize(new Dictionary<string, object> { [name] = record }));
    }

    private static (HttpStatusCode, string) Ok(object body) => (HttpStatusCode.OK, JsonSerializer.Serialize(body));
}
