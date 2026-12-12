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
/// A minimal, stateful stand-in for the Maxio routes PublicApi uses, plugged in as the primary handler
/// of the SDK's HttpClient so integration tests never reach the network or need credentials.
/// </summary>
public sealed class FakeMaxioHandler : HttpMessageHandler
{
    private readonly object _gate = new();
    private readonly Dictionary<string, int> _customers = new();
    private readonly List<(int Id, int CustomerId, string Handle)> _subscriptions = new();

    public int SubscriptionPosts { get; private set; }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
        var path = request.RequestUri!.AbsolutePath;
        lock (_gate)
        {
            if (request.Method == HttpMethod.Get && path.EndsWith("/products.json"))
            {
                return Json(HttpStatusCode.OK, "[" + Product("eshop-pro", 29900) + "," + Product("basic-plan", 2900) + "]");
            }
            if (request.Method == HttpMethod.Get && path == "/site.json")
            {
                return Json(HttpStatusCode.OK, "{\"site\":{\"id\":1,\"relationship_invoicing_enabled\":true}}");
            }
            if (request.Method == HttpMethod.Get && path == "/customers/lookup.json")
            {
                var reference = Uri.UnescapeDataString(request.RequestUri.Query.Split("reference=")[1].Split('&')[0]);
                return _customers.TryGetValue(reference, out var id)
                    ? Json(HttpStatusCode.OK, Customer(id, reference))
                    : Json(HttpStatusCode.NotFound, "");
            }
            if (request.Method == HttpMethod.Post && path == "/customers.json")
            {
                var reference = JsonDocument.Parse(body!).RootElement.GetProperty("customer").GetProperty("reference").GetString()!;
                _customers[reference] = 500 + _customers.Count;
                return Json(HttpStatusCode.Created, Customer(_customers[reference], reference));
            }
            if (request.Method == HttpMethod.Get && path.EndsWith("/subscriptions.json") && path.StartsWith("/customers/"))
            {
                var customerId = int.Parse(path.Split('/')[2]);
                return Json(HttpStatusCode.OK, "[" + string.Join(",", _subscriptions.Where(s => s.CustomerId == customerId).Select(s => Subscription(s.Id, s.Handle))) + "]");
            }
            if (request.Method == HttpMethod.Post && path == "/subscriptions.json")
            {
                SubscriptionPosts++;
                var sub = JsonDocument.Parse(body!).RootElement.GetProperty("subscription");
                var entry = (Id: 7000 + _subscriptions.Count, CustomerId: sub.GetProperty("customer_id").GetInt32(), Handle: sub.GetProperty("product_handle").GetString()!);
                _subscriptions.Add(entry);
                return Json(HttpStatusCode.Created, Subscription(entry.Id, entry.Handle));
            }
        }
        return Json(HttpStatusCode.NotFound, "{}");
    }

    private static HttpResponseMessage Json(HttpStatusCode status, string json) =>
        new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private static string Product(string handle, long cents) =>
        "{\"product\":{\"id\":1,\"handle\":\"" + handle + "\",\"name\":\"" + handle + "\",\"price_in_cents\":" + cents + ",\"interval\":1,\"interval_unit\":\"month\",\"require_credit_card\":false}}";

    private static string Customer(int id, string reference) =>
        "{\"customer\":{\"id\":" + id + ",\"reference\":\"" + reference + "\"}}";

    private static string Subscription(int id, string handle) =>
        "{\"subscription\":{\"id\":" + id + ",\"state\":\"active\",\"product_price_in_cents\":29900,\"currency\":\"USD\",\"current_period_ends_at\":\"2027-01-12T10:00:00Z\",\"created_at\":\"2026-12-12T10:00:00Z\",\"product\":{\"handle\":\"" + handle + "\",\"name\":\"" + handle + "\",\"interval\":1,\"interval_unit\":\"month\"}}}";
}
