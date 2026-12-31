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
/// An in-memory stand-in for the parts of the Maxio API the integration calls, including its rule
/// that customer and subscription references are unique.
/// </summary>
public class FakeMaxio : HttpMessageHandler
{
    public const string Family = "test-family";

    private readonly object _gate = new();

    public List<(long Id, string Reference)> Customers { get; } = new();
    public List<(long Id, long CustomerId, string Plan, string Reference, string CollectionMethod)> Subscriptions { get; } = new();
    public List<(string Method, string Url, string Authorization)> Requests { get; } = new();

    /// <summary>When set, every request is answered with this status.</summary>
    public HttpStatusCode? Failure { get; set; }

    /// <summary>Commit the next subscription create, then fail as if the response was lost.</summary>
    public bool LoseNextCreateResponse { get; set; }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
        await Task.Delay(5, cancellationToken);
        lock (_gate)
        {
            return Handle(request, body);
        }
    }

    private HttpResponseMessage Handle(HttpRequestMessage request, string? body)
    {
        var uri = request.RequestUri!;
        Requests.Add((request.Method.Method, uri.AbsoluteUri, request.Headers.Authorization?.ToString() ?? string.Empty));
        if (Failure is { } failure) return new HttpResponseMessage(failure);

        var path = uri.AbsolutePath;
        var query = uri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries)
            .Select(p => p.Split('=', 2))
            .ToDictionary(p => p[0], p => Uri.UnescapeDataString(p[1]));

        if (path.EndsWith($"/product_families/handle:{Family}/products.json"))
        {
            return Ok(new[] { Product("starter", 500, false), Product("pro", 29900, false), Product("card-only", 1250, true) });
        }
        if (path.EndsWith("/customers/lookup.json"))
        {
            var found = Customers.Where(c => c.Reference == query["reference"]).ToList();
            return found.Count == 0 ? NotFound() : Ok(new { customer = new { id = found[0].Id, reference = found[0].Reference } });
        }
        if (path.EndsWith("/customers.json") && request.Method == HttpMethod.Post)
        {
            var reference = JsonDocument.Parse(body!).RootElement.GetProperty("customer").GetProperty("reference").GetString()!;
            if (Customers.Any(c => c.Reference == reference)) return ReferenceTaken();
            var customer = (Id: 100L + Customers.Count, Reference: reference);
            Customers.Add(customer);
            return Ok(new { customer = new { id = customer.Id, reference } });
        }
        if (path.EndsWith("/subscriptions.json") && request.Method == HttpMethod.Get)
        {
            var customerId = long.Parse(path.Split('/')[^2]);
            return Ok(Subscriptions.Where(s => s.CustomerId == customerId).Select(Envelope));
        }
        if (path.EndsWith("/subscriptions/lookup.json"))
        {
            var found = Subscriptions.Where(s => s.Reference == query["reference"]).ToList();
            return found.Count == 0 ? NotFound() : Ok(Envelope(found[0]));
        }
        if (path.EndsWith("/subscriptions.json") && request.Method == HttpMethod.Post)
        {
            var input = JsonDocument.Parse(body!).RootElement.GetProperty("subscription");
            var reference = input.GetProperty("reference").GetString()!;
            if (Subscriptions.Any(s => s.Reference == reference)) return ReferenceTaken();
            var subscription = (Id: 500L + Subscriptions.Count, CustomerId: input.GetProperty("customer_id").GetInt64(),
                Plan: input.GetProperty("product_handle").GetString()!, Reference: reference,
                CollectionMethod: input.GetProperty("payment_collection_method").GetString()!);
            Subscriptions.Add(subscription);
            if (LoseNextCreateResponse)
            {
                LoseNextCreateResponse = false;
                return new HttpResponseMessage(HttpStatusCode.GatewayTimeout);
            }
            return Ok(Envelope(subscription));
        }
        return NotFound();
    }

    private static object Product(string handle, long price, bool requireCard) => new
    {
        product = new
        {
            handle,
            name = handle,
            price_in_cents = price,
            interval = 1,
            interval_unit = "month",
            require_credit_card = requireCard,
            product_family = new { handle = Family }
        }
    };

    private static object Envelope((long Id, long CustomerId, string Plan, string Reference, string CollectionMethod) s) => new
    {
        subscription = new
        {
            id = s.Id,
            reference = s.Reference,
            state = "active",
            product_price_in_cents = 29900,
            currency = "USD",
            next_assessment_at = "2030-02-01T00:00:00Z",
            created_at = "2030-01-01T00:00:00Z",
            payment_collection_method = s.CollectionMethod,
            product = new { handle = s.Plan, name = s.Plan, interval = 1, interval_unit = "month", product_family = new { handle = Family } }
        }
    };

    private static HttpResponseMessage Ok(object body) => Json(HttpStatusCode.OK, body);
    private static HttpResponseMessage NotFound() => new(HttpStatusCode.NotFound);
    private static HttpResponseMessage ReferenceTaken() => Json(HttpStatusCode.UnprocessableEntity,
        new { errors = new[] { "Reference: must be unique - that value has been taken." } });

    private static HttpResponseMessage Json(HttpStatusCode status, object body) => new(status)
    {
        Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json")
    };
}
