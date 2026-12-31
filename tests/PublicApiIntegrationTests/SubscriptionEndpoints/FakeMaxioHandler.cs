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
/// A stand-in for the Maxio API, so these tests exercise the whole PublicApi pipeline without
/// touching a real site.
/// </summary>
public class FakeMaxioHandler : HttpMessageHandler
{
    private readonly object _gate = new();
    private readonly Dictionary<string, long> _customers = new();
    private readonly List<(long CustomerId, string Reference, object Body)> _subscriptions = new();
    private long _nextId = 100;

    public bool Down { get; set; }

    public int CustomerCount => _customers.Count;

    public int SubscriptionCount => _subscriptions.Count;

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var body = request.Content == null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
        lock (_gate)
        {
            return Respond(request, body);
        }
    }

    private HttpResponseMessage Respond(HttpRequestMessage request, string? body)
    {
        if (Down)
        {
            return Json(HttpStatusCode.InternalServerError, new { });
        }

        var path = request.RequestUri!.AbsolutePath;
        var reference = Uri.UnescapeDataString(request.RequestUri.Query.Replace("?reference=", string.Empty));

        if (path == "/site.json")
        {
            return Json(HttpStatusCode.OK, new { site = new { currency = "USD", relationship_invoicing_enabled = true } });
        }

        if (path.StartsWith("/product_families/"))
        {
            return Json(HttpStatusCode.OK, new[] { new { product = Product("test-plan") } });
        }

        if (path == "/customers/lookup.json")
        {
            return _customers.TryGetValue(reference, out var id)
                ? Json(HttpStatusCode.OK, new { customer = new { id, reference } })
                : Json(HttpStatusCode.NotFound, new { });
        }

        if (path == "/customers.json")
        {
            var newReference = JsonDocument.Parse(body!).RootElement.GetProperty("customer").GetProperty("reference").GetString()!;
            var id = _customers[newReference] = _nextId++;
            return Json(HttpStatusCode.Created, new { customer = new { id, reference = newReference } });
        }

        if (path.StartsWith("/customers/") && path.EndsWith("/subscriptions.json"))
        {
            var customerId = long.Parse(path.Split('/')[2]);
            return Json(HttpStatusCode.OK, _subscriptions.Where(s => s.CustomerId == customerId)
                .Select(s => new { subscription = s.Body }));
        }

        if (path == "/subscriptions.json")
        {
            var input = JsonDocument.Parse(body!).RootElement.GetProperty("subscription");
            var subscription = new
            {
                id = _nextId++,
                state = "active",
                product_price_in_cents = 1500,
                currency = "USD",
                next_assessment_at = "2030-01-31T10:00:00-05:00",
                product = Product(input.GetProperty("product_handle").GetString()!)
            };
            _subscriptions.Add((input.GetProperty("customer_id").GetInt64(),
                input.GetProperty("reference").GetString()!, subscription));
            return Json(HttpStatusCode.Created, new { subscription });
        }

        return Json(HttpStatusCode.NotFound, new { });
    }

    private static object Product(string handle) =>
        new { handle, name = "Test plan", price_in_cents = 1500, interval = 1, interval_unit = "month" };

    private static HttpResponseMessage Json(HttpStatusCode status, object value) =>
        new(status) { Content = new StringContent(JsonSerializer.Serialize(value), Encoding.UTF8, "application/json") };
}
