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

namespace PublicApiIntegrationTests.Billing;

/// <summary>
/// An in-memory stand-in for the Maxio Advanced Billing API, plugged in at the SDK's HttpClient seam so no test
/// reaches the network. Implements only the routes the integration uses, with fault injection for the
/// failure paths (dropped connections, provider refusals, slow creates).
/// </summary>
public sealed class FakeMaxio : HttpMessageHandler
{
    private readonly object _gate = new();
    private readonly List<JsonObject> _customers = new();
    private readonly List<JsonObject> _subscriptions = new();
    private int _nextCustomerId = 1000;
    private int _nextSubscriptionId = 5000;

    public FakeMaxio(string productFamilyHandle, IEnumerable<FakeProduct>? products = null)
    {
        ProductFamilyHandle = productFamilyHandle;
        Products = (products ?? DefaultProducts()).ToList();
    }

    public string ProductFamilyHandle { get; }

    /// <summary>The site's <c>relationship_invoicing_enabled</c> flag (null = omitted).</summary>
    public bool? RelationshipInvoicingEnabled { get; set; } = true;
    public List<FakeProduct> Products { get; }

    /// <summary>Every request received (method + path + query), in order.</summary>
    public List<string> Requests { get; } = new();
    public List<HttpRequestMessage> RawRequests { get; } = new();
    public List<string> Bodies { get; } = new();

    // ---- fault injection -----------------------------------------------------------------------------------
    /// <summary>Applies the create, then drops the connection before the response (outcome unknown to the caller).</summary>
    public bool DropCreateSubscriptionResponse { get; set; }
    /// <summary>Creates the customer, then drops the connection before the response.</summary>
    public bool DropCreateCustomerResponse { get; set; }
    /// <summary>Drops the connection before the create reaches the "server" (nothing is created).</summary>
    public bool FailCreateSubscriptionBeforeApplying { get; set; }
    /// <summary>After a dropped create response, every lookup fails too (the outcome cannot be settled).</summary>
    public bool LookupsFailAfterDroppedCreate { get; set; }
    /// <summary>Every GET lookup by reference fails with a dropped connection.</summary>
    public bool LookupsUnavailable { get; set; }
    /// <summary>Create subscription is refused with 422 and these messages.</summary>
    public string[]? RejectCreateSubscription { get; set; }
    /// <summary>Delay applied inside create subscription (to widen race windows).</summary>
    public TimeSpan CreateSubscriptionDelay { get; set; }

    public int CustomerCount { get { lock (_gate) return _customers.Count; } }
    public int SubscriptionCount { get { lock (_gate) return _subscriptions.Count; } }
    public int CreateSubscriptionCalls => Count(HttpMethod.Post, "/subscriptions.json");
    public int CreateCustomerCalls => Count(HttpMethod.Post, "/customers.json");

    public int Count(HttpMethod method, string path)
    {
        lock (_gate) return Requests.Count(r => r.StartsWith(method.Method + " " + path, StringComparison.Ordinal));
    }

    public IReadOnlyList<JsonObject> SubscriptionsFor(string reference)
    {
        lock (_gate) return _subscriptions.Where(s => (string?)s["reference"] == reference).ToList();
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken);
        var path = Uri.UnescapeDataString(request.RequestUri!.AbsolutePath);
        var query = ParseQuery(request.RequestUri.Query);
        lock (_gate)
        {
            Requests.Add($"{request.Method.Method} {path}{request.RequestUri.Query}");
            RawRequests.Add(request);
            Bodies.Add(body);
        }

        if (request.Method == HttpMethod.Get && path.StartsWith("/product_families/", StringComparison.Ordinal) && path.EndsWith("/products.json", StringComparison.Ordinal))
        {
            var familyId = path["/product_families/".Length..^"/products.json".Length];
            if (familyId != "handle:" + ProductFamilyHandle)
            {
                return Json(HttpStatusCode.NotFound, "\"Product family not found\"");
            }

            var page = int.Parse(query.GetValueOrDefault("page", "1"));
            var perPage = int.Parse(query.GetValueOrDefault("per_page", "20"));
            var items = new JsonArray(Products.Skip((page - 1) * perPage).Take(perPage)
                .Select(p => (JsonNode)new JsonObject { ["product"] = p.ToJson() }).ToArray());
            return Json(HttpStatusCode.OK, items.ToJsonString());
        }

        if (request.Method == HttpMethod.Get && path == "/site.json")
        {
            var site = new JsonObject { ["id"] = 1, ["subdomain"] = "test-site" };
            if (RelationshipInvoicingEnabled is bool ri) site["relationship_invoicing_enabled"] = ri;
            return Json(HttpStatusCode.OK, new JsonObject { ["site"] = site }.ToJsonString());
        }

        if (request.Method == HttpMethod.Get && path == "/customers/lookup.json")
        {
            if (LookupsUnavailable) throw new HttpRequestException("connection reset (fake)");
            lock (_gate)
            {
                var customer = _customers.FirstOrDefault(c => (string?)c["reference"] == query.GetValueOrDefault("reference"));
                return customer is null
                    ? Json(HttpStatusCode.NotFound, "{\"errors\":[\"Not Found\"]}")
                    : Json(HttpStatusCode.OK, new JsonObject { ["customer"] = customer.DeepClone() }.ToJsonString());
            }
        }

        if (request.Method == HttpMethod.Post && path == "/customers.json")
        {
            var input = JsonNode.Parse(body)!["customer"]!.AsObject();
            lock (_gate)
            {
                var reference = (string?)input["reference"];
                if (reference is not null && _customers.Any(c => (string?)c["reference"] == reference))
                {
                    return Json(HttpStatusCode.UnprocessableEntity, "{\"errors\":[\"Reference must be unique\"]}");
                }

                var customer = new JsonObject
                {
                    ["id"] = _nextCustomerId++,
                    ["first_name"] = (string?)input["first_name"],
                    ["last_name"] = (string?)input["last_name"],
                    ["email"] = (string?)input["email"],
                    ["reference"] = reference,
                };
                _customers.Add(customer);
                if (DropCreateCustomerResponse) throw new HttpRequestException("connection reset after send (fake)");
                return Json(HttpStatusCode.Created, new JsonObject { ["customer"] = customer.DeepClone() }.ToJsonString());
            }
        }

        if (request.Method == HttpMethod.Get && path == "/subscriptions/lookup.json")
        {
            if (LookupsUnavailable) throw new HttpRequestException("connection reset (fake)");
            lock (_gate)
            {
                var subscription = _subscriptions.FirstOrDefault(s => (string?)s["reference"] == query.GetValueOrDefault("reference"));
                return subscription is null
                    ? new HttpResponseMessage(HttpStatusCode.NotFound) { Content = new StringContent("") }
                    : Json(HttpStatusCode.OK, new JsonObject { ["subscription"] = subscription.DeepClone() }.ToJsonString());
            }
        }

        if (request.Method == HttpMethod.Post && path == "/subscriptions.json")
        {
            if (FailCreateSubscriptionBeforeApplying) throw new HttpRequestException("connection refused (fake)");
            if (CreateSubscriptionDelay > TimeSpan.Zero) await Task.Delay(CreateSubscriptionDelay, cancellationToken);
            if (RejectCreateSubscription is { } reasons)
            {
                return Json(HttpStatusCode.UnprocessableEntity, JsonSerializer.Serialize(new { errors = reasons }));
            }

            var input = JsonNode.Parse(body)!["subscription"]!.AsObject();
            JsonObject created;
            lock (_gate)
            {
                var customerId = (int?)input["customer_id"];
                var customer = _customers.FirstOrDefault(c => (int?)c["id"] == customerId);
                var product = Products.FirstOrDefault(p => p.Handle == (string?)input["product_handle"]);
                if (customer is null || product is null)
                {
                    return Json(HttpStatusCode.UnprocessableEntity, "{\"errors\":[\"Customer or product not found\"]}");
                }

                // Like the real sandbox: with no payment method, only a non-automatic collection method can sign up.
                var collection = (string?)input["payment_collection_method"] ?? "automatic";
                if (collection == "automatic")
                {
                    return Json(HttpStatusCode.UnprocessableEntity, "{\"errors\":[\"No payment method was on file for the balance\"]}");
                }

                var now = new DateTimeOffset(2026, 12, 12, 10, 0, 0, TimeSpan.FromHours(-5));
                created = new JsonObject
                {
                    ["id"] = _nextSubscriptionId++,
                    ["state"] = "active",
                    ["reference"] = (string?)input["reference"],
                    ["product_price_in_cents"] = product.PriceInCents,
                    ["currency"] = "USD",
                    ["created_at"] = now.ToString("O"),
                    ["current_period_ends_at"] = now.AddMonths(1).ToString("O"),
                    ["next_assessment_at"] = now.AddMonths(1).ToString("O"),
                    ["customer"] = customer.DeepClone(),
                    ["product"] = product.ToJson(),
                };
                _subscriptions.Add(created);
            }

            if (DropCreateSubscriptionResponse)
            {
                if (LookupsFailAfterDroppedCreate) LookupsUnavailable = true;
                throw new HttpRequestException("connection reset after send (fake)");
            }
            return Json(HttpStatusCode.Created, new JsonObject { ["subscription"] = created.DeepClone() }.ToJsonString());
        }

        if (request.Method == HttpMethod.Get && path.StartsWith("/customers/", StringComparison.Ordinal) && path.EndsWith("/subscriptions.json", StringComparison.Ordinal))
        {
            var id = int.Parse(path["/customers/".Length..^"/subscriptions.json".Length]);
            lock (_gate)
            {
                var items = new JsonArray(_subscriptions.Where(s => (int?)s["customer"]?["id"] == id)
                    .Select(s => (JsonNode)new JsonObject { ["subscription"] = s.DeepClone() }).ToArray());
                return Json(HttpStatusCode.OK, items.ToJsonString());
            }
        }

        return Json(HttpStatusCode.NotFound, "{\"errors\":[\"route not faked\"]}");
    }

    private static HttpResponseMessage Json(HttpStatusCode status, string json) =>
        new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private static Dictionary<string, string> ParseQuery(string query) =>
        query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries)
            .Select(p => p.Split('=', 2))
            .ToDictionary(p => Uri.UnescapeDataString(p[0]), p => p.Length > 1 ? Uri.UnescapeDataString(p[1].Replace('+', ' ')) : "");

    public static IEnumerable<FakeProduct> DefaultProducts() => new[]
    {
        new FakeProduct(1, "test-pro", "Test Pro", 29900),
        new FakeProduct(2, "test-basic", "Test Basic", 2900),
        new FakeProduct(3, "test-retired", "Retired plan", 100, Archived: true),
    };
}

public sealed record FakeProduct(int Id, string Handle, string Name, long PriceInCents, bool Archived = false)
{
    public JsonObject ToJson() => new()
    {
        ["id"] = Id,
        ["name"] = Name,
        ["handle"] = Handle,
        ["description"] = Name + " plan",
        ["price_in_cents"] = PriceInCents,
        ["interval"] = 1,
        ["interval_unit"] = "month",
        ["archived_at"] = Archived ? "2026-01-01T00:00:00-05:00" : null,
    };
}
