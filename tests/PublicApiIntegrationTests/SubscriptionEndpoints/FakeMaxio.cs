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

/// <summary>How a write to the fake provider goes wrong.</summary>
public enum Fault
{
    None,

    /// <summary>The write is applied, then the connection drops before the answer arrives.</summary>
    DropAfterWrite,

    /// <summary>The connection drops and nothing is written.</summary>
    DropBeforeWrite,

    /// <summary>The provider refuses the write with a 422.</summary>
    Refuse
}

/// <summary>
/// A stateful stand-in for Maxio behind the SDK's HttpClient, so no test touches the network.
/// </summary>
public class FakeMaxio : HttpMessageHandler
{
    private readonly object _gate = new();
    private int _nextId = 100;

    public Dictionary<string, int> Customers { get; } = new();
    public List<FakeSubscription> Subscriptions { get; } = new();
    public List<string> Requests { get; } = new();

    public Fault CustomerFault { get; set; }
    public Fault SubscriptionFault { get; set; }
    public HttpStatusCode? FailEverythingWith { get; set; }

    /// <summary>Holds subscription creation back, so that concurrent requests overlap.</summary>
    public TimeSpan CreateDelay { get; set; }

    public int Count(string methodAndPath)
    {
        lock (_gate)
        {
            return Requests.Count(r => r == methodAndPath);
        }
    }

    public record FakeSubscription(int Id, int CustomerId, string PlanHandle, string Reference, string State);

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var path = request.RequestUri!.AbsolutePath;
        var query = request.RequestUri.Query;
        var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);

        lock (_gate)
        {
            Requests.Add($"{request.Method} {path}");
        }

        if (FailEverythingWith is { } status)
        {
            return Json(status, new { });
        }

        if (request.Method == HttpMethod.Post && path.EndsWith("/subscriptions.json") && CreateDelay > TimeSpan.Zero)
        {
            await Task.Delay(CreateDelay, cancellationToken);
        }

        lock (_gate)
        {
            if (path.Contains("/product_families/"))
            {
                return Json(HttpStatusCode.OK, new[]
                {
                    Product("eshop-pro", "Pro Plan", 29900),
                    Product("basic-plan", "Basic Plan", 2900)
                });
            }

            if (path.EndsWith("/customers/lookup.json"))
            {
                var reference = Uri.UnescapeDataString(query.Split("reference=")[1]);
                return Customers.TryGetValue(reference, out var id)
                    ? Json(HttpStatusCode.OK, new { customer = new { id, reference } })
                    : Json(HttpStatusCode.NotFound, new { });
            }

            if (request.Method == HttpMethod.Post && path.EndsWith("/customers.json"))
            {
                return CreateCustomer(body!);
            }

            if (path.EndsWith("/subscriptions.json") && path.Contains("/customers/"))
            {
                var customerId = int.Parse(path.Split('/')[^2]);
                return Json(HttpStatusCode.OK,
                    Subscriptions.Where(s => s.CustomerId == customerId).Select(Wrap).ToArray());
            }

            if (request.Method == HttpMethod.Post && path.EndsWith("/subscriptions.json"))
            {
                return CreateSubscription(body!);
            }

            if (path.EndsWith("/subscriptions/lookup.json"))
            {
                var reference = Uri.UnescapeDataString(query.Split("reference=")[1]);
                var found = Subscriptions.FirstOrDefault(s => s.Reference == reference);
                return found is null ? Json(HttpStatusCode.NotFound, new { }) : Json(HttpStatusCode.OK, Wrap(found));
            }

            return Json(HttpStatusCode.NotFound, new { });
        }
    }

    private HttpResponseMessage CreateCustomer(string body)
    {
        var reference = JsonDocument.Parse(body).RootElement.GetProperty("customer").GetProperty("reference").GetString()!;

        if (CustomerFault == Fault.DropBeforeWrite)
        {
            throw new HttpRequestException("connection reset");
        }

        if (CustomerFault == Fault.Refuse || Customers.ContainsKey(reference))
        {
            return Json(HttpStatusCode.UnprocessableEntity, new { errors = new[] { "Reference has already been taken" } });
        }

        var id = ++_nextId;
        Customers[reference] = id;

        if (CustomerFault == Fault.DropAfterWrite)
        {
            throw new HttpRequestException("connection reset");
        }

        return Json(HttpStatusCode.Created, new { customer = new { id, reference } });
    }

    private HttpResponseMessage CreateSubscription(string body)
    {
        var sent = JsonDocument.Parse(body).RootElement.GetProperty("subscription");

        if (SubscriptionFault == Fault.DropBeforeWrite)
        {
            throw new HttpRequestException("connection reset");
        }

        if (SubscriptionFault == Fault.Refuse)
        {
            return Json(HttpStatusCode.UnprocessableEntity, new { errors = new[] { "A payment method is required" } });
        }

        var subscription = new FakeSubscription(++_nextId,
            sent.GetProperty("customer_id").GetInt32(),
            sent.GetProperty("product_handle").GetString()!,
            sent.GetProperty("reference").GetString()!,
            "active");
        Subscriptions.Add(subscription);

        if (SubscriptionFault == Fault.DropAfterWrite)
        {
            throw new HttpRequestException("connection reset");
        }

        return Json(HttpStatusCode.Created, Wrap(subscription));
    }

    private static object Product(string handle, string name, long cents) =>
        new { product = new { id = 1, handle, name, price_in_cents = cents, interval = 1, interval_unit = "month" } };

    private static object Wrap(FakeSubscription s) => new
    {
        subscription = new
        {
            id = s.Id,
            state = s.State,
            reference = s.Reference,
            currency = "USD",
            product_price_in_cents = s.PlanHandle == "eshop-pro" ? 29900 : 2900,
            next_assessment_at = "2030-02-01T00:00:00+00:00",
            product = new { handle = s.PlanHandle, name = s.PlanHandle, interval = 1, interval_unit = "month" }
        }
    };

    private static HttpResponseMessage Json(HttpStatusCode status, object body) => new(status)
    {
        Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json")
    };
}
