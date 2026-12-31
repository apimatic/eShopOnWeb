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

/// <summary>How the fake should misbehave on the next create of a kind.</summary>
public enum Fault
{
    None,
    /// <summary>The write is applied, then the connection drops.</summary>
    DropAfterWrite,
    /// <summary>The connection drops and nothing is written.</summary>
    DropBeforeWrite,
    /// <summary>Refused with a 422.</summary>
    Refuse,
    /// <summary>Answers 503 without writing.</summary>
    Unavailable
}

/// <summary>A small stateful stand-in for the Maxio endpoints the integration calls.</summary>
public sealed class FakeMaxio : HttpMessageHandler
{
    private readonly object _gate = new();
    private int _nextId = 1000;

    public List<(int Id, string Reference)> Customers { get; } = new();
    public List<FakeSubscription> Subscriptions { get; } = new();
    public List<(HttpMethod Method, Uri Uri, string? Body, string? Authorization)> Requests { get; } = new();

    public Fault NextCustomerFault { get; set; }
    public Fault NextSubscriptionFault { get; set; }

    /// <summary>Slows creates down so concurrent requests really overlap.</summary>
    public TimeSpan WriteDelay { get; set; }

    public int Posts(string path)
    {
        lock (_gate)
        {
            return Requests.Count(r => r.Method == HttpMethod.Post && r.Uri.AbsolutePath == path);
        }
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,
        CancellationToken cancellationToken)
    {
        var uri = request.RequestUri!;
        var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
        if (request.Method == HttpMethod.Post && WriteDelay > TimeSpan.Zero)
        {
            await Task.Delay(WriteDelay, cancellationToken);
        }

        lock (_gate)
        {
            Requests.Add((request.Method, uri, body, request.Headers.Authorization?.ToString()));
            var path = uri.AbsolutePath;
            var reference = Query(uri, "reference");

            if (request.Method == HttpMethod.Get && path.EndsWith("/products.json"))
            {
                return Json(HttpStatusCode.OK, new[]
                {
                    new { product = Product("eshop-pro", "Pro Plan", 29900) },
                    new { product = Product("basic-plan", "Basic Plan", 2900) }
                });
            }

            if (request.Method == HttpMethod.Get && path == "/customers/lookup.json")
            {
                var found = Customers.FirstOrDefault(c => c.Reference == reference);
                return found.Id == 0
                    ? new HttpResponseMessage(HttpStatusCode.NotFound)
                    : Json(HttpStatusCode.OK, new { customer = new { id = found.Id, reference } });
            }

            if (request.Method == HttpMethod.Post && path == "/customers.json")
            {
                return CreateCustomer(body!);
            }

            if (request.Method == HttpMethod.Get && path.StartsWith("/customers/") && path.EndsWith("/subscriptions.json"))
            {
                var customerId = int.Parse(path.Split('/')[2]);
                return Json(HttpStatusCode.OK, Subscriptions.Where(s => s.CustomerId == customerId)
                    .Select(s => new { subscription = s.ToJson() }));
            }

            if (request.Method == HttpMethod.Get && path == "/subscriptions/lookup.json")
            {
                var found = Subscriptions.FirstOrDefault(s => s.Reference == reference);
                return found is null
                    ? new HttpResponseMessage(HttpStatusCode.NotFound)
                    : Json(HttpStatusCode.OK, new { subscription = found.ToJson() });
            }

            if (request.Method == HttpMethod.Post && path == "/subscriptions.json")
            {
                return CreateSubscription(body!);
            }

            return new HttpResponseMessage(HttpStatusCode.NotImplemented);
        }
    }

    private HttpResponseMessage CreateCustomer(string body)
    {
        var fault = NextCustomerFault;
        NextCustomerFault = Fault.None;
        if (Fail(fault) is { } failure)
        {
            return failure;
        }

        var reference = JsonDocument.Parse(body).RootElement.GetProperty("customer").GetProperty("reference").GetString()!;
        if (Customers.Any(c => c.Reference == reference))
        {
            return Json(HttpStatusCode.UnprocessableEntity, new { errors = new[] { "Reference has already been taken" } });
        }

        var id = ++_nextId;
        Customers.Add((id, reference));
        if (fault == Fault.DropAfterWrite)
        {
            throw new HttpRequestException("connection reset");
        }

        return Json(HttpStatusCode.Created, new { customer = new { id, reference } });
    }

    private HttpResponseMessage CreateSubscription(string body)
    {
        var fault = NextSubscriptionFault;
        NextSubscriptionFault = Fault.None;
        if (Fail(fault) is { } failure)
        {
            return failure;
        }

        var sent = JsonDocument.Parse(body).RootElement.GetProperty("subscription");
        var subscription = new FakeSubscription
        {
            Id = ++_nextId,
            CustomerId = sent.GetProperty("customer_id").GetInt32(),
            PlanHandle = sent.GetProperty("product_handle").GetString()!,
            Reference = sent.GetProperty("reference").GetString()!
        };
        Subscriptions.Add(subscription);
        if (fault == Fault.DropAfterWrite)
        {
            throw new HttpRequestException("connection reset");
        }

        return Json(HttpStatusCode.Created, new { subscription = subscription.ToJson() });
    }

    private static HttpResponseMessage? Fail(Fault fault) => fault switch
    {
        Fault.DropBeforeWrite => throw new HttpRequestException("connection refused"),
        Fault.Refuse => Json(HttpStatusCode.UnprocessableEntity, new { errors = new[] { "Product is not available" } }),
        Fault.Unavailable => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable),
        _ => null
    };

    private static string? Query(Uri uri, string name) => uri.Query.TrimStart('?').Split('&')
        .Select(pair => pair.Split('=', 2))
        .Where(pair => pair[0] == name && pair.Length == 2)
        .Select(pair => Uri.UnescapeDataString(pair[1]))
        .FirstOrDefault();

    internal static object Product(string handle, string name, long price) =>
        new { id = 1, handle, name, price_in_cents = price, interval = 1, interval_unit = "month" };

    private static HttpResponseMessage Json(HttpStatusCode status, object body) => new(status)
    {
        Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json")
    };
}

public sealed class FakeSubscription
{
    public int Id { get; init; }
    public int CustomerId { get; init; }
    public string PlanHandle { get; init; } = "";
    public string Reference { get; init; } = "";
    public string State { get; set; } = "active";

    public object ToJson()
    {
        var price = PlanHandle == "eshop-pro" ? 29900 : 2900;
        return new
        {
            id = Id,
            state = State,
            reference = Reference,
            currency = "USD",
            product_price_in_cents = price,
            next_assessment_at = "2030-02-01T00:00:00Z",
            created_at = "2030-01-01T00:00:00Z",
            product = FakeMaxio.Product(PlanHandle, PlanHandle, price)
        };
    }
}
