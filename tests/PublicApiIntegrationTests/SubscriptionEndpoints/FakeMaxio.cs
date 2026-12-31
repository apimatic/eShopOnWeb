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
/// Stands in for Maxio at the HTTP transport, so the real SDK, gateway and endpoints all run.
/// </summary>
public class FakeMaxio : HttpMessageHandler
{
    private const int CustomerId = 501;

    private readonly object _gate = new();
    private readonly List<Dictionary<string, object?>> _subscriptions = new();
    private bool _hasCustomer;

    public List<(HttpMethod Method, Uri Uri, string? Body)> Requests { get; } = new();

    /// <summary>When set, subscription creates answer with this status and body.</summary>
    public (HttpStatusCode Status, string Body)? CreateSubscriptionResponse { get; set; }

    public bool DropSubscriptionCreate { get; set; }

    public HttpStatusCode? FailEverythingWith { get; set; }

    public int Count(HttpMethod method, string path) =>
        Requests.Count(r => r.Method == method && r.Uri.AbsolutePath == path);

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,
        CancellationToken cancellationToken)
    {
        var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
        lock (_gate)
        {
            Requests.Add((request.Method, request.RequestUri!, body));
            return Respond(request.Method, request.RequestUri!.AbsolutePath, body);
        }
    }

    private HttpResponseMessage Respond(HttpMethod method, string path, string? body)
    {
        if (FailEverythingWith is { } status)
        {
            return Json(status, "{}");
        }

        if (path.EndsWith("/products.json", StringComparison.Ordinal))
        {
            return Json(HttpStatusCode.OK, """
                [
                  {"product":{"id":1,"handle":"pro","name":"Pro Plan","price_in_cents":29900,"interval":1,"interval_unit":"month"}},
                  {"product":{"id":2,"handle":"basic","name":"Basic Plan","price_in_cents":2900,"interval":1,"interval_unit":"month"}},
                  {"product":{"id":3,"handle":"retired","name":"Retired","price_in_cents":100,"archived_at":"2026-01-01T00:00:00Z"}}
                ]
                """);
        }

        if (path == "/customers/lookup.json")
        {
            return _hasCustomer
                ? Json(HttpStatusCode.OK, $$$"""{"customer":{"id":{{{CustomerId}}}}}""")
                : Json(HttpStatusCode.NotFound, "{}");
        }

        if (method == HttpMethod.Post && path == "/customers.json")
        {
            _hasCustomer = true;
            return Json(HttpStatusCode.Created, $$$"""{"customer":{"id":{{{CustomerId}}}}}""");
        }

        if (path == $"/customers/{CustomerId}/subscriptions.json")
        {
            return Json(HttpStatusCode.OK,
                JsonSerializer.Serialize(_subscriptions.Select(s => new { subscription = s })));
        }

        if (method == HttpMethod.Post && path == "/subscriptions.json")
        {
            if (DropSubscriptionCreate)
            {
                throw new HttpRequestException("connection reset");
            }

            if (CreateSubscriptionResponse is { } canned)
            {
                return Json(canned.Status, canned.Body);
            }

            using var document = JsonDocument.Parse(body!);
            var handle = document.RootElement.GetProperty("subscription").GetProperty("product_handle").GetString();
            var subscription = new Dictionary<string, object?>
            {
                ["id"] = 900 + _subscriptions.Count,
                ["state"] = "active",
                ["product_price_in_cents"] = 29900,
                ["currency"] = "USD",
                ["next_assessment_at"] = "2027-01-31T00:00:00Z",
                ["product"] = new { handle, name = "Pro Plan" }
            };
            _subscriptions.Add(subscription);
            return Json(HttpStatusCode.Created, JsonSerializer.Serialize(new { subscription }));
        }

        return Json(HttpStatusCode.NotFound, "{}");
    }

    private static HttpResponseMessage Json(HttpStatusCode status, string json) => new(status)
    {
        Content = new StringContent(json, Encoding.UTF8, "application/json")
    };
}
