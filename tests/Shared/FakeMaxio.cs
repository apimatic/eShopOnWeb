using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace Microsoft.eShopWeb.Tests.Shared;

/// <summary>
/// An in-process stand-in for the Maxio Advanced Billing API, plugged in at the SDK's HttpClient seam.
/// It keeps customers and subscriptions in memory, records every request, and can inject the failures the
/// integration must survive (dropped connections after the write landed, 5xx, 422, slow creates).
/// </summary>
public sealed class FakeMaxio : HttpMessageHandler
{
    public const string FamilyHandle = "test-family";

    private readonly object _gate = new();
    private readonly Dictionary<string, int> _customersByReference = new(StringComparer.Ordinal);
    private readonly List<JsonObject> _subscriptions = new();
    private int _nextId = 1000;

    public FakeMaxio()
    {
        Products.Add(Product(1, "fake-basic", "Basic", 2900));
        Products.Add(Product(2, "fake-pro", "Pro", 29900));
        Products.Add(Product(3, "fake-archived", "Archived", 100, archived: true));
        Products.Add(Product(4, "fake-card", "Needs a card", 500, requireCreditCard: true));
    }

    /// <summary>Products returned for the family, in order (each is a Maxio <c>product</c> object).</summary>
    public List<JsonObject> Products { get; } = new();

    /// <summary>Every request received: "METHOD /path".</summary>
    public ConcurrentQueue<string> Requests { get; } = new();

    public int Count(string method, string pathPrefix) =>
        Requests.Count(r => r.StartsWith($"{method} {pathPrefix}", StringComparison.Ordinal));

    /// <summary>Apply the next subscription create, then drop the connection (outcome unknown to the caller).</summary>
    public int DropConnectionAfterCreatingSubscriptions { get; set; }

    /// <summary>Drop the connection before applying the next subscription creates.</summary>
    public int DropConnectionBeforeCreatingSubscriptions { get; set; }

    /// <summary>Apply the next customer create, then drop the connection.</summary>
    public int DropConnectionAfterCreatingCustomers { get; set; }

    /// <summary>Answer subscription lookups by reference with 404 even when the subscription exists.</summary>
    public bool HideSubscriptionsFromLookup { get; set; }

    /// <summary>When set, a subscription create waits for it before answering.</summary>
    public TaskCompletionSource? HoldSubscriptionCreate { get; set; }

    /// <summary>Signalled when a subscription create has arrived.</summary>
    public TaskCompletionSource SubscriptionCreateArrived { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Optional override: return a response to short-circuit the fake for a request.</summary>
    public Func<HttpRequestMessage, HttpResponseMessage?>? Override { get; set; }

    public static JsonObject Product(int id, string handle, string name, long priceInCents,
        bool archived = false, bool requireCreditCard = false, string familyHandle = FamilyHandle) => new()
    {
        ["id"] = id,
        ["handle"] = handle,
        ["name"] = name,
        ["description"] = $"{name} plan",
        ["price_in_cents"] = priceInCents,
        ["interval"] = 1,
        ["interval_unit"] = "month",
        ["archived_at"] = archived ? "2024-01-01T00:00:00-05:00" : null,
        ["require_credit_card"] = requireCreditCard,
        ["product_family"] = new JsonObject { ["id"] = 77, ["handle"] = familyHandle, ["name"] = "Family" },
    };

    public void SeedCustomer(string reference, int id)
    {
        lock (_gate)
        {
            _customersByReference[reference] = id;
        }
    }

    public IReadOnlyList<JsonObject> Subscriptions
    {
        get
        {
            lock (_gate)
            {
                return _subscriptions.Select(s => (JsonObject)s.DeepClone()).ToList();
            }
        }
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var path = Uri.UnescapeDataString(request.RequestUri!.AbsolutePath);
        Requests.Enqueue($"{request.Method} {path}");
        var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);

        if (Override?.Invoke(request) is { } overridden)
        {
            return overridden;
        }

        if (request.Method == HttpMethod.Get && Regex.Match(path, "^/product_families/(.+)/products\\.json$") is { Success: true } family)
        {
            return ListProducts(family.Groups[1].Value, request.RequestUri);
        }

        if (request.Method == HttpMethod.Get && path == "/customers/lookup.json")
        {
            var reference = Query(request.RequestUri, "reference");
            lock (_gate)
            {
                return _customersByReference.TryGetValue(reference ?? "", out var id)
                    ? Json(HttpStatusCode.OK, new JsonObject { ["customer"] = Customer(id, reference!) })
                    : Json(HttpStatusCode.NotFound, new JsonObject { ["errors"] = new JsonArray("Customer not found") });
            }
        }

        if (request.Method == HttpMethod.Post && path == "/customers.json")
        {
            var customer = JsonNode.Parse(body!)!["customer"]!;
            var reference = (string?)customer["reference"];
            int id;
            lock (_gate)
            {
                if (reference is not null && _customersByReference.ContainsKey(reference))
                {
                    return Json((HttpStatusCode)422, new JsonObject { ["errors"] = new JsonArray("Reference: must be unique - that value has been taken.") });
                }

                id = _nextId++;
                if (reference is not null)
                {
                    _customersByReference[reference] = id;
                }
            }

            if (DropConnectionAfterCreatingCustomers > 0)
            {
                DropConnectionAfterCreatingCustomers--;
                throw new HttpRequestException("connection reset after the customer was created");
            }

            return Json(HttpStatusCode.Created, new JsonObject { ["customer"] = Customer(id, reference ?? "") });
        }

        if (request.Method == HttpMethod.Get && Regex.Match(path, "^/customers/(\\d+)/subscriptions\\.json$") is { Success: true } list)
        {
            var customerId = int.Parse(list.Groups[1].Value);
            lock (_gate)
            {
                var array = new JsonArray(_subscriptions
                    .Where(s => (int)s["customer"]!["id"]! == customerId)
                    .Select(s => (JsonNode)new JsonObject { ["subscription"] = s.DeepClone() })
                    .ToArray());
                return Json(HttpStatusCode.OK, array);
            }
        }

        if (request.Method == HttpMethod.Post && path == "/subscriptions.json")
        {
            SubscriptionCreateArrived.TrySetResult();
            if (HoldSubscriptionCreate is { } hold)
            {
                await hold.Task.WaitAsync(cancellationToken);
            }

            if (DropConnectionBeforeCreatingSubscriptions > 0)
            {
                DropConnectionBeforeCreatingSubscriptions--;
                throw new HttpRequestException("connection refused before the subscription was created");
            }

            var sub = JsonNode.Parse(body!)!["subscription"]!;
            var handle = (string?)sub["product_handle"];
            var customerId = (int?)sub["customer_id"];
            var product = Products.FirstOrDefault(p => (string?)p["handle"] == handle);
            if (product is null || customerId is null)
            {
                return Json((HttpStatusCode)422, new JsonObject { ["errors"] = new JsonArray("Product must be specified.") });
            }

            JsonObject created;
            lock (_gate)
            {
                var id = _nextId++;
                created = new JsonObject
                {
                    ["id"] = id,
                    ["state"] = "active",
                    ["reference"] = (string?)sub["reference"],
                    ["product_price_in_cents"] = (long)product["price_in_cents"]!,
                    ["currency"] = "USD",
                    ["next_assessment_at"] = DateTimeOffset.UtcNow.AddMonths(1).ToString("O"),
                    ["current_period_ends_at"] = DateTimeOffset.UtcNow.AddMonths(1).ToString("O"),
                    ["activated_at"] = DateTimeOffset.UtcNow.ToString("O"),
                    ["created_at"] = DateTimeOffset.UtcNow.ToString("O"),
                    ["customer"] = Customer(customerId.Value, ""),
                    ["product"] = product.DeepClone(),
                };
                _subscriptions.Add(created);
            }

            if (DropConnectionAfterCreatingSubscriptions > 0)
            {
                DropConnectionAfterCreatingSubscriptions--;
                throw new HttpRequestException("connection reset after the subscription was created");
            }

            return Json(HttpStatusCode.Created, new JsonObject { ["subscription"] = created.DeepClone() });
        }

        if (request.Method == HttpMethod.Get && path == "/subscriptions/lookup.json")
        {
            var reference = Query(request.RequestUri, "reference");
            lock (_gate)
            {
                var match = HideSubscriptionsFromLookup ? null : _subscriptions.FirstOrDefault(s => (string?)s["reference"] == reference);
                return match is null
                    ? new HttpResponseMessage(HttpStatusCode.NotFound) { Content = new StringContent("") }
                    : Json(HttpStatusCode.OK, new JsonObject { ["subscription"] = match.DeepClone() });
            }
        }

        if (request.Method == HttpMethod.Get && Regex.Match(path, "^/subscriptions/(\\d+)\\.json$") is { Success: true } read)
        {
            var id = int.Parse(read.Groups[1].Value);
            lock (_gate)
            {
                var match = _subscriptions.FirstOrDefault(s => (int)s["id"]! == id);
                return match is null
                    ? Json(HttpStatusCode.NotFound, new JsonObject { ["errors"] = new JsonArray("Not found") })
                    : Json(HttpStatusCode.OK, new JsonObject { ["subscription"] = match.DeepClone() });
            }
        }

        return Json(HttpStatusCode.NotFound, new JsonObject { ["errors"] = new JsonArray($"No fake route for {request.Method} {path}") });
    }

    public void CancelAll(string productHandle)
    {
        lock (_gate)
        {
            foreach (var s in _subscriptions.Where(s => (string?)s["product"]!["handle"] == productHandle))
            {
                s["state"] = "canceled";
            }
        }
    }

    private HttpResponseMessage ListProducts(string familyId, Uri uri)
    {
        if (familyId != $"handle:{FamilyHandle}")
        {
            return new HttpResponseMessage(HttpStatusCode.NotFound) { Content = new StringContent("Product family not found") };
        }

        var page = int.Parse(Query(uri, "page") ?? "1");
        var perPage = int.Parse(Query(uri, "per_page") ?? "20");
        var items = Products.Skip((page - 1) * perPage).Take(perPage)
            .Select(p => (JsonNode)new JsonObject { ["product"] = p.DeepClone() })
            .ToArray();
        return Json(HttpStatusCode.OK, new JsonArray(items));
    }

    private static JsonObject Customer(int id, string reference) => new()
    {
        ["id"] = id,
        ["first_name"] = "Test",
        ["last_name"] = "Shopper",
        ["email"] = "shopper@example.com",
        ["reference"] = reference,
    };

    private static string? Query(Uri uri, string key)
    {
        foreach (var part in uri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var kv = part.Split('=', 2);
            if (Uri.UnescapeDataString(kv[0]) == key)
            {
                return kv.Length > 1 ? Uri.UnescapeDataString(kv[1].Replace('+', ' ')) : "";
            }
        }

        return null;
    }

    private static HttpResponseMessage Json(HttpStatusCode status, JsonNode body) => new(status)
    {
        Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json"),
    };
}
