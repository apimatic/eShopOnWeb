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

public enum Fault
{
    None,
    /// <summary>The connection fails and the write is not applied.</summary>
    DropBeforeApplying,
    /// <summary>The write is applied, then the connection fails.</summary>
    DropAfterApplying,
    Rejected,
    Unauthorized,
    ServiceUnavailable
}

/// <summary>
/// Stands in for Maxio behind the SDK's HttpClient, so tests never reach the network.
/// </summary>
public sealed class FakeMaxio : HttpMessageHandler
{
    public const string Family = "test-family";

    private readonly object _gate = new();
    private readonly Dictionary<string, int> _customers = new();
    private readonly List<FakeSubscription> _subscriptions = new();
    private readonly List<(HttpMethod Method, Uri Uri, string? Body)> _requests = new();
    private int _nextId = 1000;

    public Fault CustomerFault { get; set; }
    public Fault SubscriptionFault { get; set; }
    public Fault ReadFault { get; set; }
    public TimeSpan SubscriptionDelay { get; set; }

    public IReadOnlyList<(HttpMethod Method, Uri Uri, string? Body)> Requests
    {
        get { lock (_gate) return _requests.ToList(); }
    }

    public int Posts(string resource) =>
        Requests.Count(r => r.Method == HttpMethod.Post && r.Uri.AbsolutePath.EndsWith($"/{resource}.json"));

    public void SetState(string state)
    {
        lock (_gate) _subscriptions.ForEach(s => s.State = state);
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
        var path = request.RequestUri!.AbsolutePath;

        if (request.Method == HttpMethod.Post && path.EndsWith("/subscriptions.json"))
        {
            await Task.Delay(SubscriptionDelay, cancellationToken);
        }

        lock (_gate)
        {
            _requests.Add((request.Method, request.RequestUri, body));
            return request.Method == HttpMethod.Post ? Write(path, body!) : Read(path, request.RequestUri);
        }
    }

    private HttpResponseMessage Read(string path, Uri uri)
    {
        if (ReadFault == Fault.Unauthorized) return Json(HttpStatusCode.Unauthorized, new { });

        if (path.EndsWith($"/product_families/handle%3A{Family}/products.json"))
        {
            return Json(HttpStatusCode.OK, new[] { Product("test-pro", "Pro Plan", 29900), Product("test-basic", "Basic Plan", 2900) });
        }

        var reference = Uri.UnescapeDataString(uri.Query.Split("reference=").ElementAtOrDefault(1) ?? string.Empty);

        if (path.EndsWith("/customers/lookup.json"))
        {
            return _customers.TryGetValue(reference, out var id)
                ? Json(HttpStatusCode.OK, new { customer = new { id, reference } })
                : Json(HttpStatusCode.NotFound, new { });
        }

        if (path.EndsWith("/subscriptions/lookup.json"))
        {
            var found = _subscriptions.FirstOrDefault(s => s.Reference == reference);
            return found is null
                ? Json(HttpStatusCode.NotFound, new { })
                : Json(HttpStatusCode.OK, found.ToResponse());
        }

        // GET /customers/{id}/subscriptions.json
        var customerId = int.Parse(path.Split('/')[^2]);
        return Json(HttpStatusCode.OK, _subscriptions.Where(s => s.CustomerId == customerId).Select(s => s.ToResponse()));
    }

    private HttpResponseMessage Write(string path, string body)
    {
        var isCustomer = path.EndsWith("/customers.json");
        var fault = isCustomer ? CustomerFault : SubscriptionFault;
        switch (fault)
        {
            case Fault.DropBeforeApplying:
                throw new HttpRequestException("connection reset");
            case Fault.Rejected:
                return Json(HttpStatusCode.UnprocessableEntity, new { errors = new[] { "Not allowed here." } });
            case Fault.Unauthorized:
                return Json(HttpStatusCode.Unauthorized, new { });
            case Fault.ServiceUnavailable:
                return Json(HttpStatusCode.ServiceUnavailable, new { });
        }

        using var document = JsonDocument.Parse(body);
        object response;
        if (isCustomer)
        {
            var reference = document.RootElement.GetProperty("customer").GetProperty("reference").GetString()!;
            var id = _customers[reference] = _nextId++;
            response = new { customer = new { id, reference } };
        }
        else
        {
            var input = document.RootElement.GetProperty("subscription");
            var subscription = new FakeSubscription
            {
                Id = _nextId++,
                CustomerId = input.GetProperty("customer_id").GetInt32(),
                PlanHandle = input.GetProperty("product_handle").GetString()!,
                Reference = input.GetProperty("reference").GetString()!
            };
            _subscriptions.Add(subscription);
            response = subscription.ToResponse();
        }

        if (fault == Fault.DropAfterApplying) throw new HttpRequestException("connection reset");
        return Json(HttpStatusCode.Created, response);
    }

    private static object Product(string handle, string name, long priceInCents) =>
        new { product = new { id = 1, handle, name, price_in_cents = priceInCents, interval = 1, interval_unit = "month" } };

    private static HttpResponseMessage Json(HttpStatusCode status, object content) => new(status)
    {
        Content = new StringContent(JsonSerializer.Serialize(content), Encoding.UTF8, "application/json")
    };

    private sealed class FakeSubscription
    {
        public int Id { get; init; }
        public int CustomerId { get; init; }
        public string PlanHandle { get; init; } = string.Empty;
        public string Reference { get; init; } = string.Empty;
        public string State { get; set; } = "active";

        public object ToResponse() => new
        {
            subscription = new
            {
                id = Id,
                state = State,
                reference = Reference,
                currency = "USD",
                product_price_in_cents = PlanHandle == "test-pro" ? 29900 : 2900,
                next_assessment_at = "2030-01-01T00:00:00Z",
                product = new { handle = PlanHandle, name = PlanHandle }
            }
        };
    }
}
