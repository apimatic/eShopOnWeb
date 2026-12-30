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
/// Stands in for the Maxio API at the HttpClient seam. Routes are keyed "METHOD /path"; every request is
/// recorded with its body (read while it is still readable).
/// </summary>
public sealed class MaxioStub : HttpMessageHandler
{
    private readonly Dictionary<string, Func<HttpRequestMessage, HttpResponseMessage>> _routes = new();
    private readonly object _gate = new();

    public List<(string Key, string Query, string? Body)> Calls { get; } = new();

    public MaxioStub On(string key, Func<HttpRequestMessage, HttpResponseMessage> responder)
    {
        _routes[key] = responder;
        return this;
    }

    public MaxioStub On(string key, HttpStatusCode status, string json) => On(key, _ => Json(status, json));

    public int Count(string key)
    {
        lock (_gate)
        {
            return Calls.Count(c => c.Key == key);
        }
    }

    public string? LastBody(string key)
    {
        lock (_gate)
        {
            return Calls.LastOrDefault(c => c.Key == key).Body;
        }
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
        var key = $"{request.Method.Method} {request.RequestUri!.AbsolutePath}";
        lock (_gate)
        {
            Calls.Add((key, request.RequestUri.Query, body));
        }

        if (!_routes.TryGetValue(key, out var responder))
        {
            return Json(HttpStatusCode.NotImplemented, $"{{\"errors\":[\"no stub for {key}\"]}}");
        }

        var response = responder(request);
        response.RequestMessage = request;
        return response;
    }

    public static HttpResponseMessage Json(HttpStatusCode status, string json) =>
        new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    public static string Product(string handle, long priceInCents, bool requireCard = false) =>
        JsonSerializer.Serialize(new
        {
            product = new
            {
                id = Math.Abs(handle.GetHashCode()),
                handle,
                name = handle,
                price_in_cents = priceInCents,
                interval = 1,
                interval_unit = "month",
                require_credit_card = requireCard,
            },
        });

    public static string Products(params string[] products) => "[" + string.Join(",", products) + "]";

    public static string Customer(int id, string reference) =>
        JsonSerializer.Serialize(new { customer = new { id, reference, email = "shopper@example.com", first_name = "a", last_name = "b" } });

    public static string Subscription(int id, string handle, string state, long priceInCents = 29900) =>
        JsonSerializer.Serialize(new
        {
            subscription = new
            {
                id,
                state,
                product_price_in_cents = priceInCents,
                currency = "USD",
                current_period_ends_at = "2027-01-30T11:55:44+05:00",
                next_assessment_at = "2027-01-30T11:55:44+05:00",
                created_at = "2026-12-30T11:55:44+05:00",
                product = new { id = 1, handle, name = handle, price_in_cents = priceInCents, interval = 1, interval_unit = "month" },
            },
        });

    public static string Subscriptions(params string[] subscriptions) => "[" + string.Join(",", subscriptions) + "]";

    public static string Site(bool relationshipInvoicing) =>
        JsonSerializer.Serialize(new { site = new { id = 1, subdomain = "test-site", relationship_invoicing_enabled = relationshipInvoicing, test = true } });
}
