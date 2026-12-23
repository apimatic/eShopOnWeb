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

/// <summary>Behaviour of the next subscription or customer create.</summary>
public enum WriteFault
{
    None,

    /// <summary>The record is created, then the connection drops before the reply.</summary>
    DropAfterWriting,

    /// <summary>The connection drops and nothing is created.</summary>
    DropWithoutWriting,

    /// <summary>422 with an error list.</summary>
    Reject
}

/// <summary>An in-memory stand-in for the parts of Maxio the integration calls.</summary>
public sealed class FakeMaxio : HttpMessageHandler
{
    private readonly object _gate = new();
    private int _nextId = 1000;

    public List<(HttpMethod Method, Uri Uri, string? Authorization, string? Body)> Requests { get; } = new();
    public Dictionary<string, int> Customers { get; } = new();
    public List<FakeSubscription> Subscriptions { get; } = new();

    public WriteFault SubscriptionFault { get; set; }
    public WriteFault CustomerFault { get; set; }
    public HttpStatusCode? PlanListStatus { get; set; }
    public TimeSpan WriteDelay { get; set; }

    public int CustomerCreates => CountPosts("/customers.json");
    public int SubscriptionCreates => CountPosts("/subscriptions.json");

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,
        CancellationToken cancellationToken)
    {
        var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
        var uri = request.RequestUri!;
        lock (_gate)
        {
            Requests.Add((request.Method, uri, request.Headers.Authorization?.ToString(), body));
        }

        if (request.Method == HttpMethod.Post)
        {
            await Task.Delay(WriteDelay, cancellationToken);
        }

        lock (_gate)
        {
            return Respond(request.Method, Uri.UnescapeDataString(uri.AbsolutePath), uri.Query, body);
        }
    }

    private HttpResponseMessage Respond(HttpMethod method, string path, string query, string? body)
    {
        var reference = query.StartsWith("?reference=") ? Uri.UnescapeDataString(query["?reference=".Length..]) : null;

        if (method == HttpMethod.Get && path.EndsWith("/product_families/handle:test-family/products.json"))
        {
            return PlanListStatus is { } status
                ? Json(status, new { })
                : Json(HttpStatusCode.OK, new object[]
                {
                    Product("pro-plan", "Pro Plan", 29900),
                    Product("basic-plan", "Basic Plan", 2900),
                    Product("retired-plan", "Retired Plan", 100, archivedAt: "2020-01-01T00:00:00Z")
                });
        }

        if (method == HttpMethod.Get && path.EndsWith("/customers/lookup.json"))
        {
            return Customers.TryGetValue(reference!, out var id)
                ? Json(HttpStatusCode.OK, Customer(id, reference!))
                : Json(HttpStatusCode.NotFound, new { });
        }

        if (method == HttpMethod.Post && path.EndsWith("/customers.json"))
        {
            var sent = JsonDocument.Parse(body!).RootElement.GetProperty("customer").GetProperty("reference").GetString()!;
            return Write(CustomerFault, () =>
            {
                if (Customers.ContainsKey(sent))
                {
                    return Json(HttpStatusCode.UnprocessableEntity, new { errors = new[] { "Reference: has already been taken." } });
                }
                Customers[sent] = ++_nextId;
                return Json(HttpStatusCode.Created, Customer(_nextId, sent));
            });
        }

        if (method == HttpMethod.Get && path.Contains("/customers/") && path.EndsWith("/subscriptions.json"))
        {
            var customerId = int.Parse(path.Split('/')[^2]);
            return Json(HttpStatusCode.OK, Subscriptions.Where(s => s.CustomerId == customerId).Select(Wrap).ToArray());
        }

        if (method == HttpMethod.Get && path.EndsWith("/subscriptions/lookup.json"))
        {
            var found = Subscriptions.FirstOrDefault(s => s.Reference == reference);
            return found is null ? Json(HttpStatusCode.NotFound, new { }) : Json(HttpStatusCode.OK, Wrap(found));
        }

        if (method == HttpMethod.Post && path.EndsWith("/subscriptions.json"))
        {
            var sent = JsonDocument.Parse(body!).RootElement.GetProperty("subscription");
            return Write(SubscriptionFault, () =>
            {
                var created = new FakeSubscription(++_nextId,
                    sent.GetProperty("customer_id").GetInt32(),
                    sent.GetProperty("product_handle").GetString()!,
                    sent.GetProperty("reference").GetString()!);
                Subscriptions.Add(created);
                return Json(HttpStatusCode.Created, Wrap(created));
            });
        }

        return Json(HttpStatusCode.NotFound, new { });
    }

    private static HttpResponseMessage Write(WriteFault fault, Func<HttpResponseMessage> write)
    {
        switch (fault)
        {
            case WriteFault.DropWithoutWriting:
                throw new HttpRequestException("connection reset");
            case WriteFault.DropAfterWriting:
                write();
                throw new HttpRequestException("connection reset");
            case WriteFault.Reject:
                return Json(HttpStatusCode.UnprocessableEntity, new { errors = new[] { "A payment method is required." } });
            default:
                return write();
        }
    }

    private int CountPosts(string suffix)
    {
        lock (_gate)
        {
            return Requests.Count(r => r.Method == HttpMethod.Post && r.Uri.AbsolutePath.EndsWith(suffix));
        }
    }

    private static object Product(string handle, string name, long priceInCents, string? archivedAt = null) => new
    {
        product = new { id = 1, handle, name, price_in_cents = priceInCents, interval = 1, interval_unit = "month", archived_at = archivedAt }
    };

    private static object Customer(int id, string reference) => new { customer = new { id, reference } };

    private static object Wrap(FakeSubscription s) => new
    {
        subscription = new
        {
            id = s.Id,
            state = s.State,
            reference = s.Reference,
            currency = "USD",
            product_price_in_cents = s.ProductHandle == "pro-plan" ? 29900 : 2900,
            next_assessment_at = "2030-01-01T00:00:00Z",
            created_at = "2029-12-01T00:00:00Z",
            product = new { handle = s.ProductHandle, name = s.ProductHandle, interval = 1, interval_unit = "month" }
        }
    };

    private static HttpResponseMessage Json(HttpStatusCode status, object value) => new(status)
    {
        Content = new StringContent(JsonSerializer.Serialize(value), Encoding.UTF8, "application/json")
    };
}

public sealed class FakeSubscription
{
    public FakeSubscription(int id, int customerId, string productHandle, string reference)
    {
        Id = id;
        CustomerId = customerId;
        ProductHandle = productHandle;
        Reference = reference;
    }

    public int Id { get; }
    public int CustomerId { get; }
    public string ProductHandle { get; }
    public string Reference { get; }
    public string State { get; set; } = "active";
}
