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

namespace Microsoft.eShopWeb.IntegrationTests.Billing;

/// <summary>How the next create call misbehaves.</summary>
public enum FakeFault
{
    None,
    /// <summary>The provider stores the object, then the connection drops before the response is read.</summary>
    DropAfterLanding,
    /// <summary>The connection drops before the provider stores anything.</summary>
    DropBeforeLanding,
    /// <summary>The provider answers 422 with an errors list.</summary>
    Reject422,
}

/// <summary>
/// An in-process stand-in for the Maxio Advanced Billing HTTP API, used as the SDK's HttpClient primary handler.
/// It keeps customers and subscriptions by reference (like Maxio's lookup endpoints) and records every request
/// so tests can count what actually reached the provider. Shared by the xUnit and MSTest suites (linked file).
/// </summary>
public sealed class FakeMaxio : HttpMessageHandler
{
    private readonly object _gate = new();
    private readonly Dictionary<string, JsonObject> _customers = new(StringComparer.Ordinal);
    private readonly Dictionary<string, JsonObject> _subscriptions = new(StringComparer.Ordinal);
    private int _nextId = 1000;

    public List<(HttpMethod Method, string Host, string Path, string Query, string? Body)> Calls { get; } = new();

    public List<JsonObject> Products { get; } = new()
    {
        Product(1, "eshop-pro", "Pro Plan", 29900),
        Product(2, "basic-plan", "Basic Plan", 2900),
    };

    /// <summary>When set, every products page returns this many generated products (to exercise the page cap).</summary>
    public int? ProductsPerPageOverride { get; set; }

    public bool RelationshipInvoicing { get; set; } = true;
    public FakeFault NextCustomerCreate { get; set; }
    public FakeFault NextSubscriptionCreate { get; set; }
    public TimeSpan SubscriptionCreateDelay { get; set; } = TimeSpan.Zero;

    public int CountCalls(HttpMethod method, string pathSuffix)
    {
        lock (_gate)
        {
            return Calls.Count(c => c.Method == method && c.Path.EndsWith(pathSuffix, StringComparison.Ordinal));
        }
    }

    public int SubscriptionCount { get { lock (_gate) { return _subscriptions.Count; } } }
    public int CustomerCount { get { lock (_gate) { return _customers.Count; } } }

    public static JsonObject Product(int id, string handle, string name, long priceInCents, bool archived = false)
    {
        var product = new JsonObject
        {
            ["id"] = id,
            ["handle"] = handle,
            ["name"] = name,
            ["price_in_cents"] = priceInCents,
            ["interval"] = 1,
            ["interval_unit"] = "month",
        };
        if (archived)
        {
            product["archived_at"] = "2026-01-01T00:00:00-05:00";
        }
        return product;
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
        var uri = request.RequestUri!;
        var path = uri.AbsolutePath;
        lock (_gate)
        {
            Calls.Add((request.Method, uri.Host, path, uri.Query, body));
        }

        var query = ParseQuery(uri.Query);

        if (request.Method == HttpMethod.Get && path.EndsWith("/products.json", StringComparison.Ordinal))
        {
            var page = int.Parse(query.GetValueOrDefault("page", "1"));
            if (ProductsPerPageOverride is int perPage)
            {
                var generated = Enumerable.Range(0, perPage)
                    .Select(i => new JsonObject { ["product"] = Product(page * 10000 + i, $"gen-{page}-{i}", $"Gen {page}-{i}", 100) });
                return Json(HttpStatusCode.OK, new JsonArray(generated.ToArray<JsonNode?>()));
            }
            var items = page == 1
                ? Products.Select(p => (JsonNode?)new JsonObject { ["product"] = p.DeepClone() }).ToArray()
                : Array.Empty<JsonNode?>();
            return Json(HttpStatusCode.OK, new JsonArray(items));
        }

        if (request.Method == HttpMethod.Get && path.EndsWith("/site.json", StringComparison.Ordinal))
        {
            return Json(HttpStatusCode.OK, new JsonObject
            {
                ["site"] = new JsonObject { ["id"] = 1, ["relationship_invoicing_enabled"] = RelationshipInvoicing },
            });
        }

        if (request.Method == HttpMethod.Get && path.EndsWith("/customers/lookup.json", StringComparison.Ordinal))
        {
            lock (_gate)
            {
                return _customers.TryGetValue(query.GetValueOrDefault("reference", ""), out var customer)
                    ? Json(HttpStatusCode.OK, new JsonObject { ["customer"] = customer.DeepClone() })
                    : new HttpResponseMessage(HttpStatusCode.NotFound);
            }
        }

        if (request.Method == HttpMethod.Post && path.EndsWith("/customers.json", StringComparison.Ordinal))
        {
            var input = JsonNode.Parse(body!)!["customer"]!.AsObject();
            var reference = input["reference"]?.GetValue<string>() ?? "";
            var fault = NextCustomerCreate;
            NextCustomerCreate = FakeFault.None;
            if (fault == FakeFault.DropBeforeLanding) throw new HttpRequestException("connection reset (before landing)");
            if (fault == FakeFault.Reject422)
            {
                return Json(HttpStatusCode.UnprocessableEntity, new JsonObject { ["errors"] = new JsonArray("Email address: is invalid.") });
            }

            JsonObject customer;
            lock (_gate)
            {
                if (_customers.ContainsKey(reference))
                {
                    return Json(HttpStatusCode.UnprocessableEntity, new JsonObject { ["errors"] = new JsonArray("Reference must be unique.") });
                }
                customer = new JsonObject
                {
                    ["id"] = ++_nextId,
                    ["reference"] = reference,
                    ["email"] = input["email"]?.GetValue<string>(),
                    ["first_name"] = input["first_name"]?.GetValue<string>(),
                    ["last_name"] = input["last_name"]?.GetValue<string>(),
                };
                _customers[reference] = customer;
            }

            if (fault == FakeFault.DropAfterLanding) throw new HttpRequestException("connection reset (after landing)");
            return Json(HttpStatusCode.Created, new JsonObject { ["customer"] = customer.DeepClone() });
        }

        if (request.Method == HttpMethod.Get && path.EndsWith("/subscriptions/lookup.json", StringComparison.Ordinal))
        {
            lock (_gate)
            {
                return _subscriptions.TryGetValue(query.GetValueOrDefault("reference", ""), out var subscription)
                    ? Json(HttpStatusCode.OK, new JsonObject { ["subscription"] = subscription.DeepClone() })
                    : new HttpResponseMessage(HttpStatusCode.NotFound);
            }
        }

        if (request.Method == HttpMethod.Post && path.EndsWith("/subscriptions.json", StringComparison.Ordinal))
        {
            if (SubscriptionCreateDelay > TimeSpan.Zero)
            {
                await Task.Delay(SubscriptionCreateDelay, cancellationToken);
            }

            var input = JsonNode.Parse(body!)!["subscription"]!.AsObject();
            var reference = input["reference"]?.GetValue<string>() ?? "";
            var handle = input["product_handle"]?.GetValue<string>();
            var fault = NextSubscriptionCreate;
            NextSubscriptionCreate = FakeFault.None;
            if (fault == FakeFault.DropBeforeLanding) throw new HttpRequestException("connection reset (before landing)");
            if (fault == FakeFault.Reject422)
            {
                return Json(HttpStatusCode.UnprocessableEntity, new JsonObject { ["errors"] = new JsonArray("No payment method was on file for the $299.00 balance") });
            }

            var product = Products.FirstOrDefault(p => p["handle"]!.GetValue<string>() == handle);
            JsonObject subscription;
            lock (_gate)
            {
                subscription = new JsonObject
                {
                    ["id"] = ++_nextId,
                    ["state"] = "active",
                    ["reference"] = reference,
                    ["currency"] = "USD",
                    ["product_price_in_cents"] = product?["price_in_cents"]?.GetValue<long>() ?? 0,
                    ["payment_collection_method"] = input["payment_collection_method"]?.GetValue<string>() ?? "automatic",
                    ["created_at"] = "2026-12-12T06:54:53+05:00",
                    ["current_period_ends_at"] = "2027-01-12T06:54:53+05:00",
                    ["next_assessment_at"] = "2027-01-12T06:54:53+05:00",
                    ["customer"] = new JsonObject { ["id"] = input["customer_id"]?.GetValue<int>() },
                    ["product"] = product?.DeepClone(),
                };
                _subscriptions[reference] = subscription;
            }

            if (fault == FakeFault.DropAfterLanding) throw new HttpRequestException("connection reset (after landing)");
            return Json(HttpStatusCode.Created, new JsonObject { ["subscription"] = subscription.DeepClone() });
        }

        if (request.Method == HttpMethod.Get && path.EndsWith("/subscriptions.json", StringComparison.Ordinal))
        {
            var customerId = query.GetValueOrDefault("customer_id", "");
            var page = int.Parse(query.GetValueOrDefault("page", "1"));
            lock (_gate)
            {
                var items = page == 1
                    ? _subscriptions.Values
                        .Where(s => s["customer"]?["id"]?.ToString() == customerId)
                        .Select(s => (JsonNode?)new JsonObject { ["subscription"] = s.DeepClone() })
                        .ToArray()
                    : Array.Empty<JsonNode?>();
                return Json(HttpStatusCode.OK, new JsonArray(items));
            }
        }

        return new HttpResponseMessage(HttpStatusCode.NotFound);
    }

    private static Dictionary<string, string> ParseQuery(string query) =>
        query.TrimStart('?')
            .Split('&', StringSplitOptions.RemoveEmptyEntries)
            .Select(pair => pair.Split('=', 2))
            .GroupBy(parts => Uri.UnescapeDataString(parts[0]))
            .ToDictionary(g => g.Key, g => Uri.UnescapeDataString(g.First().ElementAtOrDefault(1) ?? ""));

    private static HttpResponseMessage Json(HttpStatusCode status, JsonNode node) => new(status)
    {
        Content = new StringContent(node.ToJsonString(new JsonSerializerOptions()), Encoding.UTF8, "application/json"),
    };
}
