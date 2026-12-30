using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

/// <summary>
/// Stands in for Maxio at the SDK's HttpClient seam: every request the SDK sends is recorded (body buffered while
/// readable) and answered by <see cref="Responder"/>. No network traffic.
/// </summary>
public sealed class MaxioStub : HttpMessageHandler
{
    private readonly object _gate = new();

    public List<(HttpMethod Method, string Path, string Query, string? Body)> Calls { get; } = new();

    public Func<HttpMethod, string, HttpResponseMessage> Responder { get; set; } = (_, _) => Json(HttpStatusCode.NotFound, "{}");

    public int Count(HttpMethod method, string pathFragment)
    {
        lock (_gate) return Calls.Count(c => c.Method == method && c.Path.Contains(pathFragment, StringComparison.Ordinal));
    }

    public string? LastBody(HttpMethod method, string pathFragment)
    {
        lock (_gate) return Calls.LastOrDefault(c => c.Method == method && c.Path.Contains(pathFragment, StringComparison.Ordinal)).Body;
    }

    public void Reset(Func<HttpMethod, string, HttpResponseMessage> responder)
    {
        lock (_gate)
        {
            Calls.Clear();
            Responder = responder;
        }
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
        var path = Uri.UnescapeDataString(request.RequestUri!.AbsolutePath);
        Func<HttpMethod, string, HttpResponseMessage> responder;
        lock (_gate)
        {
            Calls.Add((request.Method, path, request.RequestUri.Query, body));
            responder = Responder;
        }
        var response = responder(request.Method, path);
        response.RequestMessage = request;
        return response;
    }

    public static HttpResponseMessage Json(HttpStatusCode status, string json) =>
        new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    // ------------------------------------------------------------------ canned Maxio payloads

    public const int CustomerId = 77;

    public const string ProductsJson = """
        [
          { "product": { "id": 1, "handle": "eshop-pro", "name": "Pro Plan", "price_in_cents": 29900, "interval": 1, "interval_unit": "month" } },
          { "product": { "id": 2, "handle": "basic-plan", "name": "Basic Plan", "price_in_cents": 2900, "interval": 1, "interval_unit": "month" } },
          { "product": { "id": 3, "handle": "old-plan", "name": "Old Plan", "price_in_cents": 100, "interval": 1, "interval_unit": "month", "archived_at": "2024-01-01T00:00:00Z" } }
        ]
        """;

    public const string SiteJson = """{ "site": { "id": 1, "relationship_invoicing_enabled": true } }""";

    public static string CustomerJson(string reference) =>
        $$"""{ "customer": { "id": {{CustomerId}}, "reference": "{{reference}}", "email": "demouser@microsoft.com", "first_name": "Demouser", "last_name": "Customer" } }""";

    public static string Subscription(int id, string handle, string state, long priceInCents = 29900) =>
        $$"""
        { "subscription": {
            "id": {{id}}, "state": "{{state}}", "product_price_in_cents": {{priceInCents}}, "currency": "USD",
            "next_assessment_at": "2027-01-30T10:00:00-05:00", "current_period_ends_at": "2027-01-30T10:00:00-05:00",
            "created_at": "2026-12-30T10:00:00-05:00",
            "customer": { "id": {{CustomerId}} },
            "product": { "id": 1, "handle": "{{handle}}", "name": "{{handle}}", "price_in_cents": {{priceInCents}} } } }
        """;

    public static string List(params string[] subscriptions) => "[" + string.Join(",", subscriptions) + "]";
}
