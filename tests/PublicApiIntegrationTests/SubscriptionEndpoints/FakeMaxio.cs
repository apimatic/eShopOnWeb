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

public enum Fault
{
    None,
    /// <summary>The write takes effect, then the connection drops before the response arrives.</summary>
    DropAfterWrite,
    /// <summary>The connection drops and nothing is written.</summary>
    DropBeforeWrite,
    Reject
}

/// <summary>An in-memory stand-in for the Maxio routes the application calls.</summary>
public class FakeMaxio : HttpMessageHandler
{
    private readonly object _gate = new();
    private readonly Dictionary<string, int> _customers = new();
    private readonly List<FakeSubscription> _subscriptions = new();
    private int _nextId = 1000;

    public record FakeSubscription(int Id, int CustomerId, string PlanHandle, string Reference)
    {
        public string State { get; set; } = "active";
    }

    /// <summary>
    /// Like Maxio, list a subscription as pending while its creation is still in progress.
    /// </summary>
    public bool ShowsPendingWhileCreating { get; set; }
    private FakeSubscription? _inFlight;

    public List<(HttpMethod Method, Uri Uri, string? Authorization, string? Body)> Requests { get; } = new();
    public Fault CustomerFault { get; set; }
    public Fault SubscriptionFault { get; set; }

    /// <summary>Holds subscription creation open, to overlap concurrent requests.</summary>
    public TimeSpan SubscriptionDelay { get; set; }

    public IReadOnlyList<FakeSubscription> Subscriptions
    {
        get { lock (_gate) { return _subscriptions.ToList(); } }
    }

    public int CustomerCount
    {
        get { lock (_gate) { return _customers.Count; } }
    }

    public int Posts(string path)
    {
        lock (_gate) { return Requests.Count(r => r.Method == HttpMethod.Post && r.Uri.AbsolutePath == path); }
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
        var uri = request.RequestUri!;
        lock (_gate) { Requests.Add((request.Method, uri, request.Headers.Authorization?.ToString(), body)); }

        var path = uri.AbsolutePath;
        var query = System.Web.HttpUtility.ParseQueryString(uri.Query);

        if (request.Method == HttpMethod.Get && path.StartsWith("/product_families/") && path.EndsWith("/products.json"))
        {
            return Json(HttpStatusCode.OK, """
                [
                  {"product":{"id":1,"handle":"eshop-pro","name":"Pro Plan","price_in_cents":29900,"interval":1,"interval_unit":"month"}},
                  {"product":{"id":2,"handle":"basic-plan","name":"Basic Plan","price_in_cents":2900,"interval":1,"interval_unit":"month"}},
                  {"product":{"id":3,"handle":"old-plan","name":"Old Plan","price_in_cents":100,"archived_at":"2020-01-01T00:00:00Z"}}
                ]
                """);
        }

        lock (_gate)
        {
            if (request.Method == HttpMethod.Get && path == "/customers/lookup.json")
            {
                return _customers.TryGetValue(query["reference"]!, out var id)
                    ? Json(HttpStatusCode.OK, Customer(id, query["reference"]!))
                    : new HttpResponseMessage(HttpStatusCode.NotFound);
            }

            if (request.Method == HttpMethod.Get && path.StartsWith("/customers/") && path.EndsWith("/subscriptions.json"))
            {
                var customerId = int.Parse(path.Split('/')[2]);
                var items = _subscriptions.Append(_inFlight).Where(s => s?.CustomerId == customerId)
                    .Select(s => Subscription(s!));
                return Json(HttpStatusCode.OK, "[" + string.Join(",", items) + "]");
            }

            if (request.Method == HttpMethod.Get && path == "/subscriptions/lookup.json")
            {
                var found = _subscriptions.FirstOrDefault(s => s.Reference == query["reference"]);
                return found is null
                    ? new HttpResponseMessage(HttpStatusCode.NotFound)
                    : Json(HttpStatusCode.OK, Subscription(found));
            }
        }

        if (request.Method == HttpMethod.Post && path == "/customers.json")
        {
            var reference = JsonNode.Parse(body!)!["customer"]!["reference"]!.GetValue<string>();
            lock (_gate)
            {
                if (CustomerFault == Fault.Reject)
                {
                    return Json(HttpStatusCode.UnprocessableEntity, """{"errors":["Email is invalid"]}""");
                }
                if (CustomerFault == Fault.DropBeforeWrite)
                {
                    throw new HttpRequestException("connection reset");
                }

                _customers[reference] = ++_nextId;
                if (CustomerFault == Fault.DropAfterWrite)
                {
                    throw new HttpRequestException("connection reset");
                }

                return Json(HttpStatusCode.Created, Customer(_nextId, reference));
            }
        }

        if (request.Method == HttpMethod.Post && path == "/subscriptions.json")
        {
            var subscription = JsonNode.Parse(body!)!["subscription"]!;
            if (ShowsPendingWhileCreating)
            {
                lock (_gate)
                {
                    _inFlight = new FakeSubscription(999, subscription["customer_id"]!.GetValue<int>(),
                        subscription["product_handle"]!.GetValue<string>(), "in-flight") { State = "pending" };
                }
            }
            await Task.Delay(SubscriptionDelay, cancellationToken);
            lock (_gate)
            {
                _inFlight = null;
                if (SubscriptionFault == Fault.Reject)
                {
                    return Json(HttpStatusCode.UnprocessableEntity, """{"errors":["No payment method on file"]}""");
                }
                if (SubscriptionFault == Fault.DropBeforeWrite)
                {
                    throw new HttpRequestException("connection reset");
                }

                var created = new FakeSubscription(++_nextId,
                    subscription["customer_id"]!.GetValue<int>(),
                    subscription["product_handle"]!.GetValue<string>(),
                    subscription["reference"]!.GetValue<string>());
                _subscriptions.Add(created);
                if (SubscriptionFault == Fault.DropAfterWrite)
                {
                    throw new HttpRequestException("connection reset");
                }

                return Json(HttpStatusCode.Created, Subscription(created));
            }
        }

        throw new InvalidOperationException($"Unexpected Maxio call: {request.Method} {path}");
    }

    private static string Customer(int id, string reference) =>
        JsonSerializer.Serialize(new { customer = new { id, reference } });

    private static string Subscription(FakeSubscription s) => JsonSerializer.Serialize(new
    {
        subscription = new
        {
            id = s.Id,
            state = s.State,
            reference = s.Reference,
            currency = "USD",
            product_price_in_cents = s.PlanHandle == "eshop-pro" ? 29900 : 2900,
            next_assessment_at = "2030-01-01T00:00:00Z",
            product = new { handle = s.PlanHandle, name = s.PlanHandle, interval = 1, interval_unit = "month" }
        }
    });

    private static HttpResponseMessage Json(HttpStatusCode status, string json) =>
        new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
}
