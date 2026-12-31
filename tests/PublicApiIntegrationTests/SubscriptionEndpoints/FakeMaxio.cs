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
/// Stands in for Maxio Advanced Billing underneath the SDK's HttpClient, keeping just enough state
/// to behave like the calls the integration makes.
/// </summary>
public sealed class FakeMaxio : HttpMessageHandler
{
    private readonly object _gate = new();
    private readonly Dictionary<string, int> _customers = new();
    private readonly List<(int Id, int CustomerId, string Handle)> _subscriptions = new();
    private int _nextId = 1000;

    public List<(HttpMethod Method, string Path, string? Body)> Requests { get; } = new();

    public TimeSpan WriteDelay { get; set; }

    /// <summary>Answer this status to subscription creates without creating anything.</summary>
    public HttpStatusCode? RefuseSubscriptionWith { get; set; }

    /// <summary>Drop the connection on subscription creates, after or without creating.</summary>
    public Fault SubscriptionFault { get; set; }

    public Fault CustomerFault { get; set; }

    public HttpStatusCode? FailEverythingWith { get; set; }

    public enum Fault
    {
        None,
        DropAfterApplying,
        DropBeforeApplying
    }

    public int Count(HttpMethod method, string path)
    {
        lock (_gate)
        {
            return Requests.Count(r => r.Method == method && r.Path == path);
        }
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,
        CancellationToken cancellationToken)
    {
        var path = request.RequestUri!.AbsolutePath;
        var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
        lock (_gate)
        {
            Requests.Add((request.Method, path, body));
        }

        if (request.Method == HttpMethod.Post)
        {
            await Task.Delay(WriteDelay, cancellationToken);
        }

        if (FailEverythingWith is { } failure)
        {
            return Json(failure, new { errors = new[] { "nope" } });
        }

        lock (_gate)
        {
            if (path.EndsWith("/products.json"))
            {
                return Json(HttpStatusCode.OK, new object[]
                {
                    new { product = Product("pro", "Pro", 29900) },
                    new { product = Product("basic", "Basic", 2900) },
                    new { product = new { handle = "retired", name = "Retired", archived_at = "2020-01-01T00:00:00Z" } }
                });
            }

            if (path == "/customers/lookup.json")
            {
                var reference = Uri.UnescapeDataString(request.RequestUri.Query.Split("reference=")[1]);
                return _customers.TryGetValue(reference, out var id)
                    ? Json(HttpStatusCode.OK, new { customer = new { id, reference } })
                    : new HttpResponseMessage(HttpStatusCode.NotFound);
            }

            if (path == "/customers.json")
            {
                return Apply(CustomerFault, () =>
                {
                    var reference = JsonDocument.Parse(body!).RootElement
                        .GetProperty("customer").GetProperty("reference").GetString()!;
                    var id = _customers[reference] = _nextId++;
                    return Json(HttpStatusCode.Created, new { customer = new { id, reference } });
                });
            }

            if (path == "/subscriptions.json")
            {
                if (RefuseSubscriptionWith is { } refusal)
                {
                    return Json(refusal, new { errors = new[] { "That product cannot be subscribed to." } });
                }

                return Apply(SubscriptionFault, () =>
                {
                    var subscription = JsonDocument.Parse(body!).RootElement.GetProperty("subscription");
                    var created = (_nextId++, subscription.GetProperty("customer_id").GetInt32(),
                        subscription.GetProperty("product_handle").GetString()!);
                    _subscriptions.Add(created);
                    return Json(HttpStatusCode.Created, new { subscription = Subscription(created) });
                });
            }

            var customerId = int.Parse(path.Split('/')[2]);
            return Json(HttpStatusCode.OK, _subscriptions
                .Where(s => s.CustomerId == customerId)
                .Select(s => new { subscription = Subscription(s) }));
        }
    }

    private static HttpResponseMessage Apply(Fault fault, Func<HttpResponseMessage> change)
    {
        if (fault == Fault.DropBeforeApplying)
        {
            throw new HttpRequestException("connection reset");
        }

        var response = change();
        return fault == Fault.DropAfterApplying ? throw new HttpRequestException("connection reset") : response;
    }

    private static object Product(string handle, string name, int priceInCents) =>
        new { handle, name, price_in_cents = priceInCents, interval = 1, interval_unit = "month" };

    private static object Subscription((int Id, int CustomerId, string Handle) subscription)
    {
        var price = subscription.Handle == "pro" ? 29900 : 2900;
        return new
        {
            id = subscription.Id,
            state = "active",
            currency = "USD",
            product_price_in_cents = price,
            next_assessment_at = "2027-02-01T00:00:00Z",
            product = Product(subscription.Handle, subscription.Handle, price)
        };
    }

    private static HttpResponseMessage Json(HttpStatusCode status, object value) =>
        new(status)
        {
            Content = new StringContent(JsonSerializer.Serialize(value), Encoding.UTF8, "application/json")
        };
}
