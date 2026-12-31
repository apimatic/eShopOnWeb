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
/// Stands in for the Maxio API so the whole stack can be tested without credentials or network.
/// </summary>
public class FakeMaxioHandler : HttpMessageHandler
{
    private readonly object _sync = new();

    public Dictionary<string, long> Customers { get; } = new();
    public List<(long Id, long CustomerId, string PlanHandle)> Subscriptions { get; } = new();

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var path = request.RequestUri!.AbsolutePath;
        var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);

        lock (_sync)
        {
            if (path.EndsWith("/products.json"))
            {
                return Json(HttpStatusCode.OK, new[] { new { product = Product("eshop-pro") }, new { product = Product("basic-plan") } });
            }

            if (path.EndsWith("/site.json"))
            {
                return Json(HttpStatusCode.OK, new { site = new { relationship_invoicing_enabled = true } });
            }

            if (path.EndsWith("/customers/lookup.json"))
            {
                var reference = Uri.UnescapeDataString(request.RequestUri.Query.Split("reference=")[1]);
                return Customers.TryGetValue(reference, out var id)
                    ? Json(HttpStatusCode.OK, new { customer = new { id, reference } })
                    : new HttpResponseMessage(HttpStatusCode.NotFound);
            }

            if (path.EndsWith("/customers.json"))
            {
                using var document = JsonDocument.Parse(body!);
                var reference = document.RootElement.GetProperty("customer").GetProperty("reference").GetString()!;
                Customers.Add(reference, 100 + Customers.Count);
                return Json(HttpStatusCode.Created, new { customer = new { id = Customers[reference], reference } });
            }

            if (path.EndsWith("/subscriptions.json") && request.Method == HttpMethod.Post)
            {
                using var document = JsonDocument.Parse(body!);
                var subscription = document.RootElement.GetProperty("subscription");
                var created = (Id: 500L + Subscriptions.Count,
                    CustomerId: subscription.GetProperty("customer_id").GetInt64(),
                    PlanHandle: subscription.GetProperty("product_handle").GetString()!);
                Subscriptions.Add(created);
                return Json(HttpStatusCode.Created, new { subscription = Subscription(created.Id, created.PlanHandle) });
            }

            if (path.EndsWith("/subscriptions.json"))
            {
                var customerId = long.Parse(path.Split('/')[^2]);
                return Json(HttpStatusCode.OK, Subscriptions.Where(s => s.CustomerId == customerId)
                    .Select(s => new { subscription = Subscription(s.Id, s.PlanHandle) }));
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        }
    }

    private static object Product(string handle) => new
    {
        handle,
        name = handle,
        price_in_cents = handle == "eshop-pro" ? 29900 : 2900,
        interval = 1,
        interval_unit = "month",
        require_credit_card = false
    };

    private static object Subscription(long id, string planHandle) => new
    {
        id,
        state = "active",
        currency = "USD",
        product_price_in_cents = planHandle == "eshop-pro" ? 29900 : 2900,
        next_assessment_at = "2030-02-01T00:00:00Z",
        created_at = "2030-01-01T00:00:00Z",
        product = Product(planHandle)
    };

    private static HttpResponseMessage Json(HttpStatusCode status, object body) => new(status)
    {
        Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json")
    };
}
