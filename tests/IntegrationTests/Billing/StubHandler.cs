using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.IntegrationTests.Billing;

/// <summary>
/// Fake transport for the Maxio SDK client: answers each request from <see cref="Responder"/> and records every request
/// (method, path, buffered body) so tests can count what reached "Maxio".
/// </summary>
public sealed class StubHandler : HttpMessageHandler
{
    public StubHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) => Responder = responder;

    public Func<HttpRequestMessage, HttpResponseMessage> Responder { get; set; }

    public List<(HttpMethod Method, string PathAndQuery, string? Body)> Requests { get; } = new();

    public int Count(HttpMethod method, string pathPrefix)
    {
        lock (Requests)
        {
            return Requests.FindAll(r => r.Method == method && r.PathAndQuery.StartsWith(pathPrefix, StringComparison.Ordinal)).Count;
        }
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        // Buffer the body now: the SDK disposes request content after each attempt.
        var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
        lock (Requests)
        {
            Requests.Add((request.Method, request.RequestUri!.PathAndQuery, body));
        }
        var response = Responder(request);
        response.RequestMessage = request;
        return response;
    }

    public static HttpResponseMessage Json(HttpStatusCode status, string json) =>
        new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    public static string SubscriptionJson(int id, string reference, string productHandle = "eshop-pro", string state = "active") =>
        "{\"subscription\":{\"id\":" + id + ",\"state\":\"" + state + "\",\"reference\":\"" + reference + "\"," +
        "\"product_price_in_cents\":29900,\"currency\":\"USD\"," +
        "\"current_period_ends_at\":\"2027-01-12T11:50:34-05:00\",\"created_at\":\"2026-12-12T11:50:34-05:00\"," +
        "\"product\":{\"id\":1,\"handle\":\"" + productHandle + "\",\"name\":\"Pro Plan\",\"price_in_cents\":29900," +
        "\"interval\":1,\"interval_unit\":\"month\"}}}";

    public static string ProductJson(int id, string handle, bool archived = false) =>
        "{\"product\":{\"id\":" + id + ",\"handle\":\"" + handle + "\",\"name\":\"Plan " + id + "\"," +
        "\"price_in_cents\":2900,\"interval\":1,\"interval_unit\":\"month\",\"require_credit_card\":false" +
        (archived ? ",\"archived_at\":\"2026-01-01T00:00:00-05:00\"" : "") + "}}";

    public const string SiteJson = """{"site":{"id":1,"subdomain":"test-site","relationship_invoicing_enabled":true}}""";
}
