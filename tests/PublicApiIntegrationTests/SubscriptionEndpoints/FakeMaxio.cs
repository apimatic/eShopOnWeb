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

/// <summary>
/// In-memory stand-in for the Maxio Advanced Billing HTTP API, plugged in as the SDK client's primary handler.
/// Records every request so tests can count what reached the provider, and can inject faults.
/// </summary>
internal sealed class FakeMaxio : HttpMessageHandler
{
    private readonly object _gate = new();
    private readonly Dictionary<int, JsonObject> _subscriptions = new();
    private int _nextSubscriptionId = 5000;

    public const int CustomerId = 77;

    public ConcurrentQueue<string> Calls { get; } = new();
    public string? CustomerReference { get; set; }
    public string? LastCollectionMethod { get; private set; }

    /// <summary>Drop the connection on the next create, after the subscription was created.</summary>
    public bool DropNextCreateAfterApplying { get; set; }

    /// <summary>Drop the connection on the next create, before anything was created.</summary>
    public bool DropNextCreateBeforeApplying { get; set; }

    /// <summary>Answer the next create with this 422 message.</summary>
    public string? RejectNextCreateWith { get; set; }

    public int Count(string methodAndPathPrefix) => Calls.Count(c => c.StartsWith(methodAndPathPrefix, StringComparison.Ordinal));

    public int AddSubscription(string handle, string state = "active")
    {
        lock (_gate)
        {
            var id = _nextSubscriptionId++;
            _subscriptions[id] = Subscription(id, handle, state);
            return id;
        }
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var path = request.RequestUri!.AbsolutePath;
        var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
        Calls.Enqueue($"{request.Method} {path}");

        // Small delay so concurrent requests genuinely overlap.
        await Task.Delay(25, cancellationToken);

        lock (_gate)
        {
            return Route(request, path, body);
        }
    }

    private HttpResponseMessage Route(HttpRequestMessage request, string path, string? body)
    {
        var method = request.Method.Method;

        if (method == "GET" && path == "/site.json")
            return Json(HttpStatusCode.OK, new JsonObject { ["site"] = new JsonObject { ["id"] = 1, ["subdomain"] = "test-site", ["relationship_invoicing_enabled"] = true } });

        if (method == "GET" && path.StartsWith("/product_families/", StringComparison.Ordinal) && path.EndsWith("/products.json", StringComparison.Ordinal))
        {
            var page = request.RequestUri!.Query.Contains("page=1") ? 1 : 2;
            var products = new JsonArray();
            if (page == 1)
            {
                products.Add(new JsonObject { ["product"] = Product(1, "pro-plan", "Pro", 29900) });
                products.Add(new JsonObject { ["product"] = Product(2, "basic-plan", "Basic", 2900) });
                var archived = Product(3, "old-plan", "Old", 100);
                archived["archived_at"] = "2024-01-01T00:00:00Z";
                products.Add(new JsonObject { ["product"] = archived });
            }
            return Json(HttpStatusCode.OK, products);
        }

        if (method == "GET" && path == "/customers/lookup.json")
        {
            var reference = Uri.UnescapeDataString(request.RequestUri!.Query.Split("reference=")[1].Split('&')[0]);
            return CustomerReference is not null && string.Equals(reference, CustomerReference, StringComparison.Ordinal)
                ? Json(HttpStatusCode.OK, new JsonObject { ["customer"] = Customer() })
                : Json(HttpStatusCode.NotFound, new JsonObject { ["errors"] = new JsonArray("Not Found") });
        }

        if (method == "POST" && path == "/customers.json")
        {
            var customer = JsonNode.Parse(body!)!["customer"]!;
            CustomerReference = customer["reference"]!.GetValue<string>();
            return Json(HttpStatusCode.Created, new JsonObject { ["customer"] = Customer() });
        }

        if (method == "GET" && path == $"/customers/{CustomerId}/subscriptions.json")
        {
            var list = new JsonArray();
            foreach (var s in _subscriptions.Values)
                list.Add(new JsonObject { ["subscription"] = s.DeepClone() });
            return Json(HttpStatusCode.OK, list);
        }

        if (method == "POST" && path == "/subscriptions.json")
        {
            if (RejectNextCreateWith is { } reason)
            {
                RejectNextCreateWith = null;
                return Json(HttpStatusCode.UnprocessableEntity, new JsonObject { ["errors"] = new JsonArray(reason) });
            }
            if (DropNextCreateBeforeApplying)
            {
                DropNextCreateBeforeApplying = false;
                throw new HttpRequestException("connection reset (before apply)");
            }

            var sub = JsonNode.Parse(body!)!["subscription"]!;
            LastCollectionMethod = sub["payment_collection_method"]?.GetValue<string>();
            var id = _nextSubscriptionId++;
            _subscriptions[id] = Subscription(id, sub["product_handle"]!.GetValue<string>(), "active");

            if (DropNextCreateAfterApplying)
            {
                DropNextCreateAfterApplying = false;
                throw new HttpRequestException("connection reset (after apply)");
            }
            return Json(HttpStatusCode.Created, new JsonObject { ["subscription"] = _subscriptions[id].DeepClone() });
        }

        var segments = path.Trim('/').Split('/');
        if (segments.Length >= 2 && segments[0] == "subscriptions")
        {
            var id = int.Parse(segments[1].Replace(".json", ""));
            if (!_subscriptions.TryGetValue(id, out var existing))
                return Json(HttpStatusCode.NotFound, new JsonObject { ["errors"] = new JsonArray("Not Found") });

            if (method == "GET" && segments.Length == 2)
                return Json(HttpStatusCode.OK, new JsonObject { ["subscription"] = existing.DeepClone() });

            if (method == "POST" && segments.Length == 3 && segments[2] == "migrations.json")
            {
                var handle = JsonNode.Parse(body!)!["migration"]!["product_handle"]!.GetValue<string>();
                _subscriptions[id] = Subscription(id, handle, existing["state"]!.GetValue<string>());
                return Json(HttpStatusCode.OK, new JsonObject { ["subscription"] = _subscriptions[id].DeepClone() });
            }

            if (method == "DELETE" && segments.Length == 2)
            {
                if (existing["state"]!.GetValue<string>() == "canceled")
                    return Json(HttpStatusCode.UnprocessableEntity, new JsonObject { ["errors"] = new JsonArray("Subscription is already canceled.") });
                existing["state"] = "canceled";
                existing["canceled_at"] = "2026-12-30T12:00:00Z";
                return Json(HttpStatusCode.OK, new JsonObject { ["subscription"] = existing.DeepClone() });
            }
        }

        return Json(HttpStatusCode.NotFound, new JsonObject { ["errors"] = new JsonArray($"no fake route for {method} {path}") });
    }

    private JsonObject Customer() => new()
    {
        ["id"] = CustomerId,
        ["reference"] = CustomerReference,
        ["email"] = CustomerReference,
        ["first_name"] = "demouser",
        ["last_name"] = "eShopOnWeb shopper",
    };

    private static JsonObject Product(int id, string handle, string name, long cents) => new()
    {
        ["id"] = id,
        ["handle"] = handle,
        ["name"] = name,
        ["description"] = name + " plan",
        ["price_in_cents"] = cents,
        ["interval"] = 1,
        ["interval_unit"] = "month",
    };

    private static JsonObject Subscription(int id, string handle, string state)
    {
        var cents = handle == "pro-plan" ? 29900 : 2900;
        return new JsonObject
        {
            ["id"] = id,
            ["state"] = state,
            ["product_price_in_cents"] = cents,
            ["current_period_ends_at"] = "2027-01-30T12:00:00Z",
            ["next_assessment_at"] = "2027-01-30T12:00:00Z",
            ["customer"] = new JsonObject { ["id"] = CustomerId },
            ["product"] = Product(handle == "pro-plan" ? 1 : 2, handle, handle == "pro-plan" ? "Pro" : "Basic", cents),
        };
    }

    private static HttpResponseMessage Json(HttpStatusCode status, JsonNode payload) => new(status)
    {
        Content = new StringContent(payload.ToJsonString(), Encoding.UTF8, "application/json"),
    };
}
