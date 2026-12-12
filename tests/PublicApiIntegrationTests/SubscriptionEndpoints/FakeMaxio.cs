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
/// An in-process stand-in for the Maxio API, plugged in under the SDK's own HttpClient (the SDK's testing
/// seam). It implements just the routes the integration uses and lets a test inject failures.
/// </summary>
public sealed class FakeMaxio : HttpMessageHandler
{
    public const string Host = "maxio.test";
    public const string FamilyHandle = "eshop-test-family";

    private readonly object _gate = new();
    private int _nextId = 1000;

    public List<JsonObject> Products { get; } = new()
    {
        Product(1, "Pro", "pro-plan", 29900),
        Product(2, "Basic", "basic-plan", 2900),
        Product(3, "Legacy", "legacy-plan", 999, archived: true),
    };

    public ConcurrentDictionary<string, JsonObject> CustomersByReference { get; } = new();
    public ConcurrentDictionary<int, JsonObject> Subscriptions { get; } = new();
    public ConcurrentQueue<HttpRequestMessage> Requests { get; } = new();

    public int CreateCustomerCalls;
    public int CreateSubscriptionCalls;
    public int ReadSiteCalls;

    /// <summary>The site's invoicing architecture as reported by GET /site.json.</summary>
    public bool? RelationshipInvoicing { get; set; } = true;

    /// <summary>The payment_collection_method the last CreateSubscription carried.</summary>
    public string? LastCollectionMethod { get; private set; }

    /// <summary>Delay before answering a CreateSubscription (widens race windows).</summary>
    public TimeSpan CreateSubscriptionDelay { get; set; } = TimeSpan.Zero;

    /// <summary>When set, CreateSubscription answers 422 with this message (and creates nothing).</summary>
    public string? RejectSubscriptionWith { get; set; }

    /// <summary>When true, CreateSubscription creates the subscription, then drops the connection.</summary>
    public bool DropConnectionAfterCreatingSubscription { get; set; }

    /// <summary>When true, CreateSubscription drops the connection without creating anything.</summary>
    public bool DropConnectionBeforeCreatingSubscription { get; set; }

    /// <summary>When true, CreateCustomer creates the customer, then drops the connection.</summary>
    public bool DropConnectionAfterCreatingCustomer { get; set; }

    /// <summary>When true, every subscription read (lookup and customer list) fails at the transport.</summary>
    public bool FailSubscriptionReads { get; set; }

    /// <summary>When true, subscription reads start failing the moment a dropped create has landed.</summary>
    public bool FailSubscriptionReadsAfterCreate { get; set; }

    /// <summary>When set, the product listing always returns full pages of this many generated products.</summary>
    public bool EndlessProductPages { get; set; }

    public int Count(HttpMethod method, string pathFragment) =>
        Requests.Count(r => r.Method == method && Uri.UnescapeDataString(r.RequestUri!.AbsolutePath).Contains(pathFragment, StringComparison.Ordinal));

    public static JsonObject Product(int id, string name, string handle, long priceInCents, bool archived = false) => new()
    {
        ["id"] = id,
        ["name"] = name,
        ["handle"] = handle,
        ["description"] = name + " plan",
        ["price_in_cents"] = priceInCents,
        ["interval"] = 1,
        ["interval_unit"] = "month",
        ["archived_at"] = archived ? "2024-01-01T00:00:00-05:00" : null,
    };

    public JsonObject SeedSubscription(int customerId, string productHandle, string? reference, string state = "active")
    {
        var product = Products.First(p => (string?)p["handle"] == productHandle);
        var id = Interlocked.Increment(ref _nextId);
        var subscription = new JsonObject
        {
            ["id"] = id,
            ["state"] = state,
            ["reference"] = reference,
            ["product_price_in_cents"] = (long)product["price_in_cents"]!,
            ["currency"] = "USD",
            ["current_period_ends_at"] = DateTimeOffset.UtcNow.AddMonths(1).ToString("yyyy-MM-ddTHH:mm:sszzz"),
            ["next_assessment_at"] = DateTimeOffset.UtcNow.AddMonths(1).ToString("yyyy-MM-ddTHH:mm:sszzz"),
            ["created_at"] = DateTimeOffset.UtcNow.ToString("yyyy-MM-ddTHH:mm:sszzz"),
            ["customer"] = new JsonObject { ["id"] = customerId },
            ["product"] = product.DeepClone(),
        };
        Subscriptions[id] = subscription;
        return subscription;
    }

    public JsonObject SeedCustomer(string reference)
    {
        var id = Interlocked.Increment(ref _nextId);
        var customer = new JsonObject { ["id"] = id, ["reference"] = reference, ["email"] = "seeded@example.com" };
        CustomersByReference[reference] = customer;
        return customer;
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        Requests.Enqueue(request);
        if (request.RequestUri!.Host != Host)
        {
            return Json(HttpStatusCode.BadGateway, new JsonObject { ["error"] = "wrong host " + request.RequestUri.Host });
        }

        if (request.Headers.Authorization?.Scheme != "Basic")
        {
            return Json(HttpStatusCode.Unauthorized, new JsonObject { ["errors"] = new JsonArray("unauthorized") });
        }

        var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
        var path = Uri.UnescapeDataString(request.RequestUri.AbsolutePath);
        var query = ParseQuery(request.RequestUri.Query);

        if (request.Method == HttpMethod.Get && path == $"/product_families/handle:{FamilyHandle}/products.json")
        {
            var page = int.Parse(query.GetValueOrDefault("page", "1"));
            var perPage = int.Parse(query.GetValueOrDefault("per_page", "20"));
            if (EndlessProductPages)
            {
                var generated = Enumerable.Range(0, perPage).Select(i => (JsonNode)new JsonObject
                {
                    ["product"] = Product(page * 10_000 + i, $"Gen {page}-{i}", $"gen-{page}-{i}", 100 + i),
                });
                return Json(HttpStatusCode.OK, new JsonArray(generated.ToArray()));
            }

            var items = Products.Skip((page - 1) * perPage).Take(perPage)
                .Select(p => (JsonNode)new JsonObject { ["product"] = p.DeepClone() });
            return Json(HttpStatusCode.OK, new JsonArray(items.ToArray()));
        }

        if (request.Method == HttpMethod.Get && path.StartsWith("/product_families/", StringComparison.Ordinal))
        {
            return new HttpResponseMessage(HttpStatusCode.NotFound) { Content = new StringContent("\"Not Found\"", Encoding.UTF8, "application/json") };
        }

        if (request.Method == HttpMethod.Get && path == "/site.json")
        {
            Interlocked.Increment(ref ReadSiteCalls);
            return Json(HttpStatusCode.OK, new JsonObject
            {
                ["site"] = new JsonObject { ["id"] = 1, ["subdomain"] = "test-site", ["relationship_invoicing_enabled"] = RelationshipInvoicing },
            });
        }

        if (request.Method == HttpMethod.Get && path == "/customers/lookup.json")
        {
            return CustomersByReference.TryGetValue(query.GetValueOrDefault("reference", ""), out var found)
                ? Json(HttpStatusCode.OK, new JsonObject { ["customer"] = found.DeepClone() })
                : new HttpResponseMessage(HttpStatusCode.NotFound);
        }

        if (request.Method == HttpMethod.Post && path == "/customers.json")
        {
            Interlocked.Increment(ref CreateCustomerCalls);
            var input = JsonNode.Parse(body!)!["customer"]!;
            var reference = (string)input["reference"]!;
            lock (_gate)
            {
                if (CustomersByReference.ContainsKey(reference))
                {
                    return Json((HttpStatusCode)422, new JsonObject { ["errors"] = new JsonArray("Reference: must be unique - that value has been taken.") });
                }

                var customer = new JsonObject
                {
                    ["id"] = Interlocked.Increment(ref _nextId),
                    ["reference"] = reference,
                    ["email"] = (string)input["email"]!,
                    ["first_name"] = (string)input["first_name"]!,
                    ["last_name"] = (string)input["last_name"]!,
                };
                CustomersByReference[reference] = customer;
                if (DropConnectionAfterCreatingCustomer)
                {
                    throw new HttpRequestException("connection reset after customer was created");
                }

                return Json(HttpStatusCode.Created, new JsonObject { ["customer"] = customer.DeepClone() });
            }
        }

        if (request.Method == HttpMethod.Post && path == "/subscriptions.json")
        {
            Interlocked.Increment(ref CreateSubscriptionCalls);
            if (CreateSubscriptionDelay > TimeSpan.Zero)
            {
                await Task.Delay(CreateSubscriptionDelay, cancellationToken);
            }

            if (DropConnectionBeforeCreatingSubscription)
            {
                throw new HttpRequestException("connection refused");
            }

            if (RejectSubscriptionWith is not null)
            {
                return Json((HttpStatusCode)422, new JsonObject { ["errors"] = new JsonArray(RejectSubscriptionWith) });
            }

            var input = JsonNode.Parse(body!)!["subscription"]!;
            var collection = (string?)input["payment_collection_method"];
            LastCollectionMethod = collection;
            if (collection is null or "automatic")
            {
                // What the live sandbox answers for a paid plan with no payment method under automatic collection.
                return Json((HttpStatusCode)422, new JsonObject { ["errors"] = new JsonArray("No payment method was on file for the $299.00 balance") });
            }

            var created = SeedSubscription((int)input["customer_id"]!, (string)input["product_handle"]!, (string?)input["reference"]);
            if (DropConnectionAfterCreatingSubscription)
            {
                FailSubscriptionReads |= FailSubscriptionReadsAfterCreate;
                throw new HttpRequestException("connection reset after subscription was created");
            }

            return Json(HttpStatusCode.Created, new JsonObject { ["subscription"] = created.DeepClone() });
        }

        if (request.Method == HttpMethod.Get && path == "/subscriptions/lookup.json")
        {
            if (FailSubscriptionReads) throw new HttpRequestException("lookup unreachable");
            var reference = query.GetValueOrDefault("reference", "");
            var found = Subscriptions.Values.FirstOrDefault(s => (string?)s["reference"] == reference);
            return found is null
                ? new HttpResponseMessage(HttpStatusCode.NotFound)
                : Json(HttpStatusCode.OK, new JsonObject { ["subscription"] = found.DeepClone() });
        }

        if (request.Method == HttpMethod.Get && path.StartsWith("/customers/", StringComparison.Ordinal) && path.EndsWith("/subscriptions.json", StringComparison.Ordinal))
        {
            if (FailSubscriptionReads) throw new HttpRequestException("list unreachable");
            var customerId = int.Parse(path.Split('/')[2]);
            var items = Subscriptions.Values
                .Where(s => (int)s["customer"]!["id"]! == customerId)
                .Select(s => (JsonNode)new JsonObject { ["subscription"] = s.DeepClone() });
            return Json(HttpStatusCode.OK, new JsonArray(items.ToArray()));
        }

        return Json(HttpStatusCode.NotFound, new JsonObject { ["errors"] = new JsonArray($"fake has no route {request.Method} {path}") });
    }

    private static Dictionary<string, string> ParseQuery(string query) =>
        query.TrimStart('?')
            .Split('&', StringSplitOptions.RemoveEmptyEntries)
            .Select(pair => pair.Split('=', 2))
            .ToDictionary(kv => Uri.UnescapeDataString(kv[0]), kv => kv.Length > 1 ? Uri.UnescapeDataString(kv[1]) : "");

    private static HttpResponseMessage Json(HttpStatusCode status, JsonNode body) => new(status)
    {
        Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json"),
    };
}
