using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.RegularExpressions;

namespace Microsoft.eShopWeb.UnitTests.Maxio;

/// <summary>A subscription as held by the fake site.</summary>
public sealed class FakeSubscription
{
    public int Id { get; set; }
    public string Reference { get; set; } = string.Empty;
    public string ProductHandle { get; set; } = string.Empty;
    public string ProductName { get; set; } = "Pro Plan";
    public string State { get; set; } = "active";
    public long PriceInCents { get; set; } = 29900;
    public string Currency { get; set; } = "USD";
}

/// <summary>A customer as held by the fake site.</summary>
public sealed class FakeCustomer
{
    public int Id { get; set; } = 42;
    public string Reference { get; set; } = string.Empty;
    public string Email { get; set; } = string.Empty;
}

/// <summary>
/// A stateful in-process stand-in for the Maxio site, routed by method + path:
/// GET  /product_families/{id}/products.json          → plans page (page/per_page query)
/// POST /customers.json                               → create customer
/// GET  /customers/lookup.json?reference=…            → read customer by reference (404 when absent)
/// GET  /customers/{id}/subscriptions.json            → list customer subscriptions
/// GET  /subscriptions/lookup.json?reference=…        → find subscription by reference (404 when absent)
/// POST /subscriptions.json                           → create subscription
/// </summary>
public sealed class FakeMaxioSite
{
    private readonly List<(int Id, string Handle, string Name, long PriceInCents)> _products = new();
    private int _nextSubscriptionId = 500;

    /// <summary>When null, customer lookups 404 (the customer does not exist).</summary>
    public FakeCustomer? Customer { get; set; }

    /// <summary>The customer's subscriptions — served to both the list and the lookup routes.</summary>
    public List<FakeSubscription> Subscriptions { get; } = new();

    /// <summary>
    /// Subscriptions findable by reference only (not listed) — models a subscription an
    /// in-flight request created whose list entry a concurrent reader cannot see yet.
    /// </summary>
    public Dictionary<string, FakeSubscription> FindSubscriptionOverrides { get; } = new();

    /// <summary>When true, the plans route answers 404 (configured family not found).</summary>
    public bool FamilyNotFound { get; set; }

    /// <summary>
    /// Intercepts POST /customers.json. Return a response to answer normally; throw
    /// <see cref="HttpRequestException"/> to simulate the connection dropping after the
    /// provider may have acted (record the write inside the interceptor first, to model a
    /// landed create with a lost response).
    /// </summary>
    public Func<HttpRequestMessage, HttpResponseMessage>? CreateCustomerInterceptor { get; set; }

    /// <summary>Intercepts POST /subscriptions.json (same semantics as the customer one).</summary>
    public Func<HttpRequestMessage, HttpResponseMessage>? CreateSubscriptionInterceptor { get; set; }

    public int CreateCustomerPosts { get; private set; }
    public int CreateSubscriptionPosts { get; private set; }

    public FakeMaxioSite AddProduct(int id, string handle, string name, long priceInCents)
    {
        _products.Add((id, handle, name, priceInCents));
        return this;
    }

    public FakeMaxioSite AddProducts(int count, string handlePrefix = "plan")
    {
        for (var i = 1; i <= count; i++)
        {
            _products.Add((i, $"{handlePrefix}-{i}", $"Plan {i}", 29900));
        }

        return this;
    }

    public HttpResponseMessage Route(HttpRequestMessage request)
    {
        var path = request.RequestUri!.AbsolutePath;
        var method = request.Method.Method;

        if (method == "GET" && path.Contains("/product_families/"))
        {
            if (FamilyNotFound)
            {
                return Json(HttpStatusCode.NotFound, "\"product family not found\"");
            }

            var page = GetQueryInt(request.RequestUri, "page") ?? 1;
            var perPage = GetQueryInt(request.RequestUri, "per_page") ?? 20;
            var slice = _products.Skip((page - 1) * perPage).Take(perPage);
            var items = string.Join(",", slice.Select(p => ProductJson(p.Id, p.Handle, p.Name, p.PriceInCents)));
            return Json(HttpStatusCode.OK, $"[{items}]");
        }

        if (method == "POST" && path.EndsWith("/customers.json", StringComparison.Ordinal))
        {
            CreateCustomerPosts++;
            if (CreateCustomerInterceptor is not null)
            {
                return CreateCustomerInterceptor(request);
            }

            var body = request.Content!.ReadAsStringAsync().Result;
            Customer = new FakeCustomer
            {
                Id = 42,
                Reference = GetJsonString(body, "reference") ?? string.Empty,
                Email = GetJsonString(body, "email") ?? string.Empty,
            };
            return Json(HttpStatusCode.Created, CustomerJson(Customer));
        }

        if (method == "GET" && path.EndsWith("/customers/lookup.json", StringComparison.Ordinal))
        {
            if (Customer is null)
            {
                return Empty(HttpStatusCode.NotFound);
            }

            return Json(HttpStatusCode.OK, CustomerJson(Customer));
        }

        if (method == "GET" && path.Contains("/customers/") && path.EndsWith("/subscriptions.json", StringComparison.Ordinal))
        {
            var items = string.Join(",", Subscriptions.Select(SubscriptionJson));
            return Json(HttpStatusCode.OK, $"[{items}]");
        }

        if (method == "GET" && path.EndsWith("/subscriptions/lookup.json", StringComparison.Ordinal))
        {
            var reference = GetQueryValue(request.RequestUri, "reference") ?? string.Empty;
            if (FindSubscriptionOverrides.TryGetValue(reference, out var overridden))
            {
                return Json(HttpStatusCode.OK, SubscriptionJson(overridden));
            }

            var found = Subscriptions.FirstOrDefault(s => s.Reference == reference);
            return found is null ? Empty(HttpStatusCode.NotFound) : Json(HttpStatusCode.OK, SubscriptionJson(found));
        }

        if (method == "POST" && path.EndsWith("/subscriptions.json", StringComparison.Ordinal))
        {
            CreateSubscriptionPosts++;
            if (CreateSubscriptionInterceptor is not null)
            {
                return CreateSubscriptionInterceptor(request);
            }

            var body = request.Content!.ReadAsStringAsync().Result;
            var subscription = new FakeSubscription
            {
                Id = ++_nextSubscriptionId,
                Reference = GetJsonString(body, "reference") ?? string.Empty,
                ProductHandle = GetJsonString(body, "product_handle") ?? string.Empty,
                ProductName = GetJsonString(body, "product_handle") == "basic-plan" ? "Basic Plan" : "Pro Plan",
                State = "active",
            };
            Subscriptions.Add(subscription);
            return Json(HttpStatusCode.Created, SubscriptionJson(subscription));
        }

        throw new InvalidOperationException($"FakeMaxioSite: unrouted request {method} {request.RequestUri}");
    }

    // ------------------------------------------------------------------

    private static HttpResponseMessage Json(HttpStatusCode status, string json) =>
        new(status) { Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json") };

    private static HttpResponseMessage Empty(HttpStatusCode status) =>
        new(status) { Content = new StringContent(string.Empty) };

    private static string ProductJson(int id, string handle, string name, long priceInCents) =>
        $"{{\"product\":{{\"id\":{id},\"handle\":\"{handle}\",\"name\":\"{name}\",\"price_in_cents\":{priceInCents},\"interval\":1,\"interval_unit\":\"month\"}}}}";

    private static string CustomerJson(FakeCustomer customer) =>
        $"{{\"customer\":{{\"id\":{customer.Id},\"reference\":\"{customer.Reference}\",\"email\":\"{customer.Email}\"}}}}";

    private static string SubscriptionJson(FakeSubscription subscription) =>
        $"{{\"subscription\":{{\"id\":{subscription.Id},\"state\":\"{subscription.State}\",\"reference\":\"{subscription.Reference}\"," +
        $"\"product_price_in_cents\":{subscription.PriceInCents},\"currency\":\"{subscription.Currency}\"," +
        $"\"current_period_ends_at\":\"2027-01-01T00:00:00+00:00\",\"created_at\":\"2026-12-22T00:00:00+00:00\"," +
        $"\"product\":{{\"id\":{subscription.Id + 1000},\"handle\":\"{subscription.ProductHandle}\",\"name\":\"{subscription.ProductName}\"}}}}}}";

    private static int? GetQueryInt(Uri uri, string key)
    {
        var raw = GetQueryValue(uri, key);
        return int.TryParse(raw, out var value) ? value : null;
    }

    private static string? GetQueryValue(Uri uri, string key)
    {
        foreach (var part in uri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var pair = part.Split('=', 2);
            if (pair.Length == 2 && pair[0] == key)
            {
                return Uri.UnescapeDataString(pair[1]);
            }
        }

        return null;
    }

    private static string? GetJsonString(string json, string key)
    {
        var match = Regex.Match(json, $"\"{key}\"\\s*:\\s*\"([^\"]*)\"");
        return match.Success ? match.Groups[1].Value : null;
    }
}