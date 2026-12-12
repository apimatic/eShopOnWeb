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
/// A stateful stand-in for the Maxio API, installed as the primary handler of the SDK's HttpClient. It answers
/// the routes the integration uses and records every request (bodies are buffered here, while readable).
/// </summary>
public sealed class FakeMaxio : HttpMessageHandler
{
    private readonly object _gate = new();
    private readonly Dictionary<string, int> _customersByRef = new();
    private readonly Dictionary<string, (int Id, int CustomerId, string Plan)> _subscriptionsByRef = new();
    private int _nextId = 1000;

    public List<(HttpMethod Method, Uri Uri, string? Body)> Requests { get; } = new();

    public List<(string Handle, bool Archived)> Products { get; } = new()
    {
        ("eshop-pro", false),
        ("basic-plan", false),
        ("retired-plan", true),
    };

    /// <summary>When set, the product listing always returns a full page of this many generated products.</summary>
    public int? EndlessProductPageSize { get; set; }

    public bool RelationshipInvoicing { get; set; } = true;

    /// <summary>Drop the connection on the next POST /subscriptions.json — after creating it if true, before if false.</summary>
    public bool? DropNextSubscriptionCreate { get; set; }

    /// <summary>Drop the connection on the next POST /customers.json after creating the customer.</summary>
    public bool DropNextCustomerCreateAfterCreating { get; set; }

    /// <summary>Delay applied to POST /subscriptions.json, to widen race windows.</summary>
    public TimeSpan SubscriptionCreateDelay { get; set; } = TimeSpan.Zero;

    public int Count(HttpMethod method, string path)
    {
        lock (_gate)
        {
            return Requests.Count(r => r.Method == method && r.Uri.AbsolutePath == path);
        }
    }

    public void SeedSubscription(string customerRef, string subscriptionRef, string plan)
    {
        lock (_gate)
        {
            var customerId = _customersByRef.TryGetValue(customerRef, out var c) ? c : (_customersByRef[customerRef] = ++_nextId);
            _subscriptionsByRef[subscriptionRef] = (++_nextId, customerId, plan);
        }
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
        var path = Uri.UnescapeDataString(request.RequestUri!.AbsolutePath);
        var query = ParseQuery(request.RequestUri.Query);
        lock (_gate)
        {
            Requests.Add((request.Method, request.RequestUri, body));
        }

        if (request.Method == HttpMethod.Get && path.StartsWith("/product_families/handle:") && path.EndsWith("/products.json"))
        {
            return ListProducts(query);
        }
        if (request.Method == HttpMethod.Get && path == "/customers/lookup.json")
        {
            lock (_gate)
            {
                return _customersByRef.TryGetValue(query["reference"], out var id)
                    ? Json(HttpStatusCode.OK, new { customer = CustomerJson(id, query["reference"]) })
                    : new HttpResponseMessage(HttpStatusCode.NotFound);
            }
        }
        if (request.Method == HttpMethod.Post && path == "/customers.json")
        {
            var reference = JsonDocument.Parse(body!).RootElement.GetProperty("customer").GetProperty("reference").GetString()!;
            int id;
            lock (_gate)
            {
                if (_customersByRef.ContainsKey(reference))
                {
                    return Json(HttpStatusCode.UnprocessableEntity, new { errors = new[] { "Reference must be unique." } });
                }
                id = _customersByRef[reference] = ++_nextId;
            }
            if (DropNextCustomerCreateAfterCreating)
            {
                DropNextCustomerCreateAfterCreating = false;
                throw new HttpRequestException("connection reset (simulated)");
            }
            return Json(HttpStatusCode.Created, new { customer = CustomerJson(id, reference) });
        }
        if (request.Method == HttpMethod.Get && path == "/subscriptions/lookup.json")
        {
            lock (_gate)
            {
                return _subscriptionsByRef.TryGetValue(query["reference"], out var sub)
                    ? Json(HttpStatusCode.OK, new { subscription = SubscriptionJson(query["reference"], sub) })
                    : new HttpResponseMessage(HttpStatusCode.NotFound);
            }
        }
        if (request.Method == HttpMethod.Get && path == "/site.json")
        {
            return Json(HttpStatusCode.OK, new { site = new { id = 1, subdomain = "fake", relationship_invoicing_enabled = RelationshipInvoicing } });
        }
        if (request.Method == HttpMethod.Post && path == "/subscriptions.json")
        {
            if (SubscriptionCreateDelay > TimeSpan.Zero)
            {
                await Task.Delay(SubscriptionCreateDelay, cancellationToken);
            }
            var sub = JsonDocument.Parse(body!).RootElement.GetProperty("subscription");
            var reference = sub.GetProperty("reference").GetString()!;
            var drop = DropNextSubscriptionCreate;
            DropNextSubscriptionCreate = null;
            if (drop == false)
            {
                throw new HttpRequestException("connection refused (simulated)");
            }
            (int Id, int CustomerId, string Plan) created;
            lock (_gate)
            {
                created = (++_nextId, sub.GetProperty("customer_id").GetInt32(), sub.GetProperty("product_handle").GetString()!);
                _subscriptionsByRef[reference] = created;
            }
            if (drop == true)
            {
                throw new HttpRequestException("connection reset after send (simulated)");
            }
            return Json(HttpStatusCode.Created, new { subscription = SubscriptionJson(reference, created) });
        }
        if (request.Method == HttpMethod.Get && path.StartsWith("/customers/") && path.EndsWith("/subscriptions.json"))
        {
            var customerId = int.Parse(path.Split('/')[2]);
            lock (_gate)
            {
                var list = _subscriptionsByRef.Where(kv => kv.Value.CustomerId == customerId)
                    .Select(kv => new { subscription = SubscriptionJson(kv.Key, kv.Value) }).ToList();
                return Json(HttpStatusCode.OK, list);
            }
        }

        return new HttpResponseMessage(HttpStatusCode.NotFound);
    }

    private HttpResponseMessage ListProducts(Dictionary<string, string> query)
    {
        if (EndlessProductPageSize is int size)
        {
            var page = int.Parse(query["page"]);
            return Json(HttpStatusCode.OK, Enumerable.Range(0, size)
                .Select(i => new { product = ProductJson($"generated-{page}-{i}", archived: false) }).ToList());
        }
        return Json(HttpStatusCode.OK, Products.Select(p => new { product = ProductJson(p.Handle, p.Archived) }).ToList());
    }

    private static object ProductJson(string handle, bool archived) => new
    {
        id = Math.Abs(handle.GetHashCode()),
        name = handle == "eshop-pro" ? "Pro Plan" : handle,
        handle,
        price_in_cents = handle == "eshop-pro" ? 29900 : 2900,
        interval = 1,
        interval_unit = "month",
        archived_at = archived ? "2026-01-01T00:00:00-05:00" : null,
    };

    private static object CustomerJson(int id, string reference) => new { id, reference, email = "user@test.local" };

    private static object SubscriptionJson(string reference, (int Id, int CustomerId, string Plan) s) => new
    {
        id = s.Id,
        state = "active",
        reference,
        product_price_in_cents = s.Plan == "eshop-pro" ? 29900 : 2900,
        currency = "USD",
        next_assessment_at = "2027-01-12T07:30:04+05:00",
        activated_at = "2026-12-12T07:30:05+05:00",
        customer = new { id = s.CustomerId },
        product = ProductJson(s.Plan, archived: false),
    };

    private static HttpResponseMessage Json(HttpStatusCode status, object payload) => new(status)
    {
        Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json"),
    };

    private static Dictionary<string, string> ParseQuery(string query) =>
        query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries)
            .Select(p => p.Split('=', 2))
            .ToDictionary(p => Uri.UnescapeDataString(p[0]), p => p.Length > 1 ? Uri.UnescapeDataString(p[1]) : "");
}
