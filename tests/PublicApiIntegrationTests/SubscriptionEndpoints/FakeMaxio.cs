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

public enum WriteBehaviour
{
    Succeed,
    /// <summary>The write takes effect, then the connection drops before the reply.</summary>
    ApplyThenDropConnection,
    /// <summary>The connection drops and nothing was written.</summary>
    DropConnection,
    Reject
}

/// <summary>
/// Stands in for Maxio underneath the SDK's HttpClient, so the real client, serialization and error
/// handling run with no network.
/// </summary>
public sealed class FakeMaxio : HttpMessageHandler
{
    private readonly object _gate = new();
    private readonly Dictionary<string, int> _customers = new();
    private readonly List<(int CustomerId, JsonObject Subscription)> _subscriptions = new();
    private int _nextId = 1000;

    public WriteBehaviour CreateCustomerBehaviour { get; set; } = WriteBehaviour.Succeed;
    public WriteBehaviour CreateSubscriptionBehaviour { get; set; } = WriteBehaviour.Succeed;
    public HttpStatusCode? FailEverythingWith { get; set; }

    /// <summary>When set, a subscription create waits here, so a second request can arrive meanwhile.</summary>
    public TaskCompletionSource? HoldSubscriptionCreate { get; set; }
    public TaskCompletionSource SubscriptionCreateStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public List<string> Writes { get; } = new();
    public string? LastSubscriptionRequest { get; private set; }

    public int CustomerCreates => Writes.Count(w => w == "customer");
    public int SubscriptionCreates => Writes.Count(w => w == "subscription");

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,
        CancellationToken cancellationToken)
    {
        var path = Uri.UnescapeDataString(request.RequestUri!.AbsolutePath);
        var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);

        if (FailEverythingWith is { } status)
        {
            return Json(status, new JsonObject());
        }

        if (request.Method == HttpMethod.Get && path.EndsWith("/products.json"))
        {
            return path.Contains("handle:test-family")
                ? Json(HttpStatusCode.OK, new JsonArray(Product("pro", 29900), Product("basic", 2900)))
                : Json(HttpStatusCode.NotFound, new JsonObject());
        }

        if (request.Method == HttpMethod.Get && path.EndsWith("/site.json"))
        {
            return Json(HttpStatusCode.OK,
                new JsonObject { ["site"] = new JsonObject { ["relationship_invoicing_enabled"] = true } });
        }

        if (request.Method == HttpMethod.Get && path.EndsWith("/customers/lookup.json"))
        {
            var reference = Uri.UnescapeDataString(request.RequestUri.Query.Split("reference=")[1].Split('&')[0]);
            lock (_gate)
            {
                return _customers.TryGetValue(reference, out var id)
                    ? Json(HttpStatusCode.OK, Customer(id, reference))
                    : Json(HttpStatusCode.NotFound, new JsonObject());
            }
        }

        if (request.Method == HttpMethod.Post && path.EndsWith("/customers.json"))
        {
            return CreateCustomer(body!);
        }

        if (request.Method == HttpMethod.Get && path.EndsWith("/subscriptions.json"))
        {
            var customerId = int.Parse(path.Split('/')[^2]);
            lock (_gate)
            {
                return Json(HttpStatusCode.OK, new JsonArray(_subscriptions
                    .Where(s => s.CustomerId == customerId)
                    .Select(s => (JsonNode)new JsonObject { ["subscription"] = s.Subscription.DeepClone() })
                    .ToArray()));
            }
        }

        if (request.Method == HttpMethod.Post && path.EndsWith("/subscriptions.json"))
        {
            SubscriptionCreateStarted.TrySetResult();
            if (HoldSubscriptionCreate is { } hold)
            {
                await hold.Task.WaitAsync(cancellationToken);
            }

            return CreateSubscription(body!);
        }

        return Json(HttpStatusCode.NotFound, new JsonObject());
    }

    private HttpResponseMessage CreateCustomer(string body)
    {
        var reference = JsonNode.Parse(body)!["customer"]!["reference"]!.GetValue<string>();
        lock (_gate)
        {
            Writes.Add("customer");
            if (CreateCustomerBehaviour == WriteBehaviour.DropConnection)
            {
                throw new HttpRequestException("connection reset");
            }

            var id = ++_nextId;
            _customers.Add(reference, id);
            return CreateCustomerBehaviour == WriteBehaviour.ApplyThenDropConnection
                ? throw new HttpRequestException("connection reset")
                : Json(HttpStatusCode.Created, Customer(id, reference));
        }
    }

    private HttpResponseMessage CreateSubscription(string body)
    {
        LastSubscriptionRequest = body;
        var sent = JsonNode.Parse(body)!["subscription"]!;
        lock (_gate)
        {
            Writes.Add("subscription");
            switch (CreateSubscriptionBehaviour)
            {
                case WriteBehaviour.DropConnection:
                    throw new HttpRequestException("connection reset");
                case WriteBehaviour.Reject:
                    return Json(HttpStatusCode.UnprocessableEntity,
                        new JsonObject { ["errors"] = new JsonArray("Coupon is not valid") });
            }

            var handle = sent["product_handle"]!.GetValue<string>();
            var price = handle == "pro" ? 29900 : 2900;
            var subscription = new JsonObject
            {
                ["id"] = ++_nextId,
                ["state"] = "active",
                ["reference"] = sent["reference"]!.GetValue<string>(),
                ["currency"] = "USD",
                ["product_price_in_cents"] = price,
                ["next_assessment_at"] = "2030-01-01T00:00:00Z",
                ["created_at"] = "2029-12-01T00:00:00Z",
                ["product"] = Product(handle, price)["product"]!.DeepClone()
            };
            _subscriptions.Add((sent["customer_id"]!.GetValue<int>(), subscription));

            return CreateSubscriptionBehaviour == WriteBehaviour.ApplyThenDropConnection
                ? throw new HttpRequestException("connection reset")
                : Json(HttpStatusCode.Created, new JsonObject { ["subscription"] = subscription.DeepClone() });
        }
    }

    private static JsonObject Product(string handle, int priceInCents) => new()
    {
        ["product"] = new JsonObject
        {
            ["handle"] = handle,
            ["name"] = handle.ToUpperInvariant(),
            ["price_in_cents"] = priceInCents,
            ["interval"] = 1,
            ["interval_unit"] = "month"
        }
    };

    private static JsonObject Customer(int id, string reference) => new()
    {
        ["customer"] = new JsonObject { ["id"] = id, ["reference"] = reference }
    };

    private static HttpResponseMessage Json(HttpStatusCode status, JsonNode body) => new(status)
    {
        Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json")
    };
}
