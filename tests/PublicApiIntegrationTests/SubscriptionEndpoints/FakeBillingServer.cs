using System;
using System.Collections.Concurrent;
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
    /// <summary>The write happens but the answer never arrives.</summary>
    LoseResponse,
    /// <summary>The connection fails before anything is written.</summary>
    ConnectionFailure,
    /// <summary>The billing system refuses the request.</summary>
    Reject
}

/// <summary>An in-memory stand-in for the billing API, plugged in below the SDK's HTTP client.</summary>
public class FakeBillingServer : HttpMessageHandler
{
    private readonly object _gate = new();
    private readonly List<JsonObject> _customers = new();
    private readonly List<JsonObject> _subscriptions = new();
    private int _nextId = 1000;

    public ConcurrentQueue<string> Requests { get; } = new();

    public Fault NextCustomerCreate { get; set; }
    public Fault NextSubscriptionCreate { get; set; }
    public bool RejectCredentials { get; set; }
    public TimeSpan SubscriptionCreateDelay { get; set; }

    public int CustomerCount { get { lock (_gate) { return _customers.Count; } } }
    public int SubscriptionCount { get { lock (_gate) { return _subscriptions.Count; } } }
    public int Count(string request) => Requests.Count(r => r == request);

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,
        CancellationToken cancellationToken)
    {
        var path = Uri.UnescapeDataString(request.RequestUri!.AbsolutePath);
        var call = $"{request.Method} {path}";
        Requests.Enqueue(call);
        var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);

        if (RejectCredentials)
        {
            return Json(HttpStatusCode.Unauthorized, new JsonObject());
        }

        if (call == "GET /product_families/handle:test-family/products.json")
        {
            return Json(HttpStatusCode.OK, new JsonArray(
                Product("pro", "Pro Plan", 29900),
                Product("basic", "Basic Plan", 2900),
                Product("retired", "Retired Plan", 100, archived: true)));
        }

        if (call == "GET /customers/lookup.json")
        {
            var reference = Query(request, "reference");
            lock (_gate)
            {
                var customer = _customers.FirstOrDefault(c => (string?)c["reference"] == reference);
                return customer is null
                    ? Json(HttpStatusCode.NotFound, new JsonObject())
                    : Json(HttpStatusCode.OK, Wrap("customer", customer));
            }
        }

        if (call == "POST /customers.json")
        {
            var fault = NextCustomerCreate;
            NextCustomerCreate = Fault.None;
            ThrowIfUnreachable(fault);

            var customer = JsonNode.Parse(body!)!["customer"]!.DeepClone().AsObject();
            lock (_gate)
            {
                if (_customers.Any(c => (string?)c["reference"] == (string?)customer["reference"]))
                {
                    return Json(HttpStatusCode.UnprocessableEntity, new JsonObject
                    {
                        ["errors"] = new JsonArray("Reference: must be unique - that value has been taken.")
                    });
                }

                customer["id"] = ++_nextId;
                _customers.Add(customer);
                return fault == Fault.LoseResponse
                    ? throw new HttpRequestException("connection reset")
                    : Json(HttpStatusCode.Created, Wrap("customer", customer));
            }
        }

        if (request.Method == HttpMethod.Get && path.StartsWith("/customers/") && path.EndsWith("/subscriptions.json"))
        {
            var customerId = int.Parse(path.Split('/')[2]);
            lock (_gate)
            {
                return Json(HttpStatusCode.OK, new JsonArray(_subscriptions
                    .Where(s => (int)s["customer"]!["id"]! == customerId)
                    .Select(s => (JsonNode)Wrap("subscription", s))
                    .ToArray()));
            }
        }

        if (call == "POST /subscriptions.json")
        {
            var fault = NextSubscriptionCreate;
            NextSubscriptionCreate = Fault.None;
            ThrowIfUnreachable(fault);
            if (fault == Fault.Reject)
            {
                return Json(HttpStatusCode.UnprocessableEntity, new JsonObject
                {
                    ["errors"] = new JsonArray("A payment method is required.")
                });
            }

            await Task.Delay(SubscriptionCreateDelay, cancellationToken);
            var input = JsonNode.Parse(body!)!["subscription"]!;
            // As the sandbox does: with automatic collection and no card on file the first charge fails.
            if ((string?)input["payment_collection_method"] != "remittance")
            {
                return Json(HttpStatusCode.UnprocessableEntity, new JsonObject
                {
                    ["errors"] = new JsonArray("No payment method was on file for the balance.")
                });
            }

            var handle = (string)input["product_handle"]!;
            var price = handle == "pro" ? 29900 : 2900;
            var subscription = new JsonObject
            {
                ["state"] = "active",
                ["reference"] = (string?)input["reference"],
                ["currency"] = "USD",
                ["product_price_in_cents"] = price,
                ["next_assessment_at"] = "2030-01-31T12:00:00+00:00",
                ["current_period_ends_at"] = "2030-01-31T12:00:00+00:00",
                ["customer"] = new JsonObject { ["id"] = (int)input["customer_id"]! },
                ["product"] = Product(handle, handle + " plan", price)["product"]!.DeepClone()
            };

            lock (_gate)
            {
                subscription["id"] = ++_nextId;
                _subscriptions.Add(subscription);
                return fault == Fault.LoseResponse
                    ? throw new HttpRequestException("connection reset")
                    : Json(HttpStatusCode.Created, Wrap("subscription", subscription));
            }
        }

        if (call == "GET /subscriptions/lookup.json")
        {
            var reference = Query(request, "reference");
            lock (_gate)
            {
                var subscription = _subscriptions.FirstOrDefault(s => (string?)s["reference"] == reference);
                return subscription is null
                    ? Json(HttpStatusCode.NotFound, new JsonObject())
                    : Json(HttpStatusCode.OK, Wrap("subscription", subscription));
            }
        }

        throw new InvalidOperationException($"Unexpected billing call: {call}");
    }

    private static void ThrowIfUnreachable(Fault fault)
    {
        if (fault == Fault.ConnectionFailure)
        {
            throw new HttpRequestException("connection refused");
        }
    }

    private static JsonObject Product(string handle, string name, int priceInCents, bool archived = false)
    {
        var product = new JsonObject
        {
            ["handle"] = handle,
            ["name"] = name,
            ["price_in_cents"] = priceInCents,
            ["interval"] = 1,
            ["interval_unit"] = "month",
            ["require_credit_card"] = false
        };
        if (archived)
        {
            product["archived_at"] = "2020-01-01T00:00:00+00:00";
        }

        return new JsonObject { ["product"] = product };
    }

    private static JsonObject Wrap(string name, JsonObject value) => new() { [name] = value.DeepClone() };

    private static string? Query(HttpRequestMessage request, string name) => request.RequestUri!.Query
        .TrimStart('?')
        .Split('&')
        .Select(pair => pair.Split('=', 2))
        .Where(pair => pair[0] == name)
        .Select(pair => Uri.UnescapeDataString(pair[1]))
        .FirstOrDefault();

    private static HttpResponseMessage Json(HttpStatusCode status, JsonNode body) => new(status)
    {
        Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json")
    };
}
