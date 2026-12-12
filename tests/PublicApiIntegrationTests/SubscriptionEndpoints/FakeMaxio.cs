using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

/// <summary>
/// A tiny stateful stand-in for the Maxio API, plugged in as the primary handler of the SDK's named HttpClient so the
/// real Program, endpoints, service, store and SDK run end to end without network traffic.
/// </summary>
public sealed class FakeMaxio : HttpMessageHandler
{
    private readonly object _gate = new();
    private readonly Dictionary<string, int> _customersByReference = new();
    private readonly List<(int CustomerId, string Json)> _subscriptions = new();
    private int _nextId = 1000;

    public List<string> Calls { get; } = new();

    /// <summary>When set, subscription creates answer 422 with this message.</summary>
    public string? RejectCreatesWith { get; set; }

    public int CallCount(string methodAndPath)
    {
        lock (_gate)
        {
            return Calls.Count(c => c == methodAndPath);
        }
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
        var path = request.RequestUri!.AbsolutePath;
        var query = System.Web.HttpUtility.ParseQueryString(request.RequestUri.Query);
        lock (_gate)
        {
            Calls.Add($"{request.Method} {path}");

            if (request.Method == HttpMethod.Get && path.StartsWith("/product_families/handle%3Atest-family/products.json", StringComparison.Ordinal)
                || request.Method == HttpMethod.Get && path == "/product_families/handle:test-family/products.json")
            {
                return Json(HttpStatusCode.OK, query["page"] == "1"
                    ? "[" + Product(1, "basic-plan", "Basic Plan", 2900) + "," + Product(2, "eshop-pro", "Pro Plan", 29900) + "]"
                    : "[]");
            }
            if (request.Method == HttpMethod.Get && path == "/site.json")
            {
                return Json(HttpStatusCode.OK, """{"site":{"id":1,"subdomain":"test-site","relationship_invoicing_enabled":true}}""");
            }
            if (request.Method == HttpMethod.Get && path == "/customers/lookup.json")
            {
                return _customersByReference.TryGetValue(query["reference"]!, out var found)
                    ? Json(HttpStatusCode.OK, CustomerJson(found, query["reference"]!))
                    : new HttpResponseMessage(HttpStatusCode.NotFound);
            }
            if (request.Method == HttpMethod.Post && path == "/customers.json")
            {
                using var doc = JsonDocument.Parse(body!);
                var reference = doc.RootElement.GetProperty("customer").GetProperty("reference").GetString()!;
                var id = ++_nextId;
                _customersByReference[reference] = id;
                return Json(HttpStatusCode.Created, CustomerJson(id, reference));
            }
            if (request.Method == HttpMethod.Post && path == "/subscriptions.json")
            {
                if (RejectCreatesWith is not null)
                {
                    return Json(HttpStatusCode.UnprocessableEntity, JsonSerializer.Serialize(new { errors = new[] { RejectCreatesWith } }));
                }
                using var doc = JsonDocument.Parse(body!);
                var sub = doc.RootElement.GetProperty("subscription");
                var json = Subscription(++_nextId, sub.GetProperty("reference").GetString()!, sub.GetProperty("product_handle").GetString()!);
                _subscriptions.Add((sub.GetProperty("customer_id").GetInt32(), json));
                return Json(HttpStatusCode.Created, json);
            }
            if (request.Method == HttpMethod.Get && path.StartsWith("/customers/", StringComparison.Ordinal) && path.EndsWith("/subscriptions.json", StringComparison.Ordinal))
            {
                var customerId = int.Parse(path.Split('/')[2]);
                return Json(HttpStatusCode.OK, "[" + string.Join(",", _subscriptions.Where(s => s.CustomerId == customerId).Select(s => s.Json)) + "]");
            }
            if (request.Method == HttpMethod.Get && path.StartsWith("/subscriptions/", StringComparison.Ordinal) && path != "/subscriptions/lookup.json")
            {
                var id = path.Split('/')[2].Replace(".json", "");
                var match = _subscriptions.FirstOrDefault(s => s.Json.Contains($"\"id\":{id},"));
                return match.Json is null ? new HttpResponseMessage(HttpStatusCode.NotFound) : Json(HttpStatusCode.OK, match.Json);
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        }
    }

    private static HttpResponseMessage Json(HttpStatusCode status, string json) =>
        new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private static string CustomerJson(int id, string reference) =>
        "{\"customer\":{\"id\":" + id + ",\"reference\":\"" + reference + "\"}}";

    private static string Product(int id, string handle, string name, long priceInCents) =>
        "{\"product\":{\"id\":" + id + ",\"handle\":\"" + handle + "\",\"name\":\"" + name + "\",\"price_in_cents\":" + priceInCents +
        ",\"interval\":1,\"interval_unit\":\"month\",\"require_credit_card\":false}}";

    private static string Subscription(int id, string reference, string handle) =>
        "{\"subscription\":{\"id\":" + id + ",\"state\":\"active\",\"reference\":\"" + reference + "\",\"product_price_in_cents\":29900," +
        "\"currency\":\"USD\",\"current_period_ends_at\":\"2027-01-12T11:50:34-05:00\",\"created_at\":\"2026-12-12T11:50:34-05:00\"," +
        "\"product\":{\"id\":2,\"handle\":\"" + handle + "\",\"name\":\"Pro Plan\",\"price_in_cents\":29900,\"interval\":1,\"interval_unit\":\"month\"}}}";
}
