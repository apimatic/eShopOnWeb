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

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

/// <summary>
/// In-memory stand-in for the parts of Advanced Billing the API calls, including the behaviour
/// that idempotency relies on: customer and subscription references are unique.
/// </summary>
public class FakeMaxio : HttpMessageHandler
{
    private readonly object _gate = new();

    public List<(long Id, string Reference)> Customers { get; } = new();
    public List<(long Id, long CustomerId, string Reference, string PlanHandle)> Subscriptions { get; } = new();
    public bool Down { get; set; }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var body = request.Content is null ? null : JsonNode.Parse(await request.Content.ReadAsStringAsync(cancellationToken));
        // Yield so that concurrent callers interleave as they would over a network.
        await Task.Delay(10, cancellationToken);

        lock (_gate)
        {
            return Down ? Respond(HttpStatusCode.InternalServerError) : Handle(request, body);
        }
    }

    private HttpResponseMessage Handle(HttpRequestMessage request, JsonNode? body)
    {
        var path = request.RequestUri!.AbsolutePath;
        var reference = Uri.UnescapeDataString(request.RequestUri.Query.Replace("?reference=", ""));

        if (path == "/site.json")
        {
            return Respond(HttpStatusCode.OK, new { site = new { currency = "USD" } });
        }
        if (path.EndsWith("/products.json"))
        {
            return Respond(HttpStatusCode.OK, new[] { Product("eshop-pro"), Product("card-plan") }
                .Select(p => new { product = p }));
        }
        if (path == "/customers/lookup.json")
        {
            var match = Customers.FirstOrDefault(c => c.Reference == reference);
            return match.Id == 0
                ? Respond(HttpStatusCode.NotFound)
                : Respond(HttpStatusCode.OK, new { customer = new { id = match.Id, reference = match.Reference } });
        }
        if (path == "/customers.json")
        {
            var newReference = body!["customer"]!["reference"]!.GetValue<string>();
            if (Customers.Any(c => c.Reference == newReference))
            {
                return Taken();
            }
            Customers.Add((Customers.Count + 1, newReference));
            return Respond(HttpStatusCode.Created, new { customer = new { id = Customers.Count, reference = newReference } });
        }
        if (path.StartsWith("/customers/") && path.EndsWith("/subscriptions.json"))
        {
            var customerId = long.Parse(path.Split('/')[2]);
            return Respond(HttpStatusCode.OK, Subscriptions
                .Where(s => s.CustomerId == customerId)
                .Select(s => new { subscription = Subscription(s.Id) }));
        }
        if (path == "/subscriptions.json")
        {
            var created = body!["subscription"]!;
            var newReference = created["reference"]!.GetValue<string>();
            if (Subscriptions.Any(s => s.Reference == newReference))
            {
                return Taken();
            }
            Subscriptions.Add((Subscriptions.Count + 1, created["customer_id"]!.GetValue<long>(), newReference,
                created["product_handle"]!.GetValue<string>()));
            return Respond(HttpStatusCode.Created, new { subscription = Subscription(Subscriptions.Count) });
        }
        return Respond(HttpStatusCode.NotFound);
    }

    private static object Product(string handle) => new
    {
        handle,
        name = handle,
        price_in_cents = 29900,
        interval = 1,
        interval_unit = "month",
        require_credit_card = handle == "card-plan"
    };

    private object Subscription(long id)
    {
        var s = Subscriptions.Single(x => x.Id == id);
        return new
        {
            id = s.Id,
            state = "active",
            reference = s.Reference,
            product_price_in_cents = 29900,
            currency = "USD",
            next_assessment_at = "2030-01-01T00:00:00Z",
            customer = new { id = s.CustomerId },
            product = Product(s.PlanHandle)
        };
    }

    private static HttpResponseMessage Taken() => Respond(HttpStatusCode.UnprocessableEntity,
        new { errors = new[] { "Reference: must be unique - that value has been taken." } });

    private static HttpResponseMessage Respond(HttpStatusCode status, object? body = null) => new(status)
    {
        Content = new StringContent(body is null ? "" : JsonSerializer.Serialize(body), Encoding.UTF8, "application/json")
    };
}
