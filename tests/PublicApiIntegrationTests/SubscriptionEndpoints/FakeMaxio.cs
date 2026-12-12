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
using System.Web;
using MaxioAdvancedBilling;
using Microsoft.eShopWeb.PublicApi.Billing;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

/// <summary>
/// An in-process stand-in for the Maxio endpoints the integration uses, plugged in at the SDK's
/// HttpClient seam. It keeps customers and subscriptions unique by reference, like the provider's record,
/// and can drop a write after "landing" it to simulate a connection cut mid-call.
/// </summary>
public sealed class FakeMaxio : HttpMessageHandler
{
    public const string FamilyHandle = "test-family";

    private int _nextId = 1000;
    private readonly object _writeLock = new();

    public List<(string Handle, string Name, long PriceInCents, bool RequireCreditCard)> Products { get; } = new()
    {
        ("basic-plan", "Basic Plan", 2900, false),
        ("eshop-pro", "Pro Plan", 29900, false),
    };

    /// <summary>When set, every product page is full (PlansPerPage items) — the listing never ends on its own.</summary>
    public bool EndlessProductPages { get; set; }

    public bool? RelationshipInvoicing { get; set; } = true;
    public ConcurrentDictionary<string, JsonObject> Customers { get; } = new();
    public ConcurrentDictionary<string, JsonObject> Subscriptions { get; } = new();
    public ConcurrentQueue<string> SubscriptionPostBodies { get; } = new();
    public int CustomerPosts;
    public int SubscriptionPosts;
    public int ProductPageReads;

    /// <summary>Number of upcoming subscription POSTs that land at the "provider" but whose connection then drops.</summary>
    public int DropSubscriptionPostsAfterLanding;

    /// <summary>When set, subscription POSTs are refused with this 422 message (nothing is created).</summary>
    public string? RejectSubscriptionsWith { get; set; }

    public MaxioSubscriptionBillingService CreateService(int planCacheSeconds = 0)
    {
        var settings = Settings(planCacheSeconds);
        var client = new MaxioAdvancedBillingClient(new HttpClient(this),
            MaxioServiceCollectionExtensions.BuildClientOptions(settings, NullLoggerFactory.Instance));
        return new MaxioSubscriptionBillingService(client, new Converge(), new MemoryCache(new MemoryCacheOptions()),
            Options.Create(settings), NullLogger<MaxioSubscriptionBillingService>.Instance);
    }

    public static MaxioSettings Settings(int planCacheSeconds = 0) => new()
    {
        ApiKey = "test-placeholder-key",
        Subdomain = "test-site",
        ProductFamilyHandle = FamilyHandle,
        BaseUrl = "https://maxio.test",
        PlanCacheSeconds = planCacheSeconds,
        RequestBudgetSeconds = 30,
        AttemptTimeoutSeconds = 10,
    };

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(ct);
        await Task.Delay(30, ct); // widen race windows a little, like a real network
        var path = request.RequestUri!.AbsolutePath;
        var query = HttpUtility.ParseQueryString(request.RequestUri.Query);

        if (request.Method == HttpMethod.Get && path == $"/product_families/handle:{FamilyHandle}/products.json"
            || request.Method == HttpMethod.Get && path == $"/product_families/handle%3A{FamilyHandle}/products.json")
            return ProductsPage(int.Parse(query["page"] ?? "1"), int.Parse(query["per_page"] ?? "20"));

        if (request.Method == HttpMethod.Get && path.StartsWith("/product_families/"))
            return Json(HttpStatusCode.NotFound, "\"Product family not found\"");

        if (request.Method == HttpMethod.Get && path == "/customers/lookup.json")
            return Customers.TryGetValue(query["reference"] ?? "", out var c)
                ? Json(HttpStatusCode.OK, new JsonObject { ["customer"] = c.DeepClone() })
                : new HttpResponseMessage(HttpStatusCode.NotFound) { Content = new StringContent("") };

        if (request.Method == HttpMethod.Post && path == "/customers.json")
        {
            Interlocked.Increment(ref CustomerPosts);
            var input = JsonNode.Parse(body!)!["customer"]!;
            var reference = (string)input["reference"]!;
            lock (_writeLock)
            {
                if (Customers.ContainsKey(reference))
                    return Json(HttpStatusCode.UnprocessableEntity, new JsonObject { ["errors"] = new JsonArray("Reference: must be unique") });
                var customer = new JsonObject
                {
                    ["id"] = Interlocked.Increment(ref _nextId),
                    ["reference"] = reference,
                    ["email"] = (string?)input["email"],
                    ["first_name"] = (string?)input["first_name"],
                    ["last_name"] = (string?)input["last_name"],
                };
                Customers[reference] = customer;
                return Json(HttpStatusCode.Created, new JsonObject { ["customer"] = customer.DeepClone() });
            }
        }

        if (request.Method == HttpMethod.Get && path == "/site.json")
            return Json(HttpStatusCode.OK, new JsonObject
            {
                ["site"] = new JsonObject { ["id"] = 1, ["subdomain"] = "test-site", ["relationship_invoicing_enabled"] = RelationshipInvoicing is { } ri ? JsonValue.Create(ri) : null },
            });

        if (request.Method == HttpMethod.Get && path == "/subscriptions/lookup.json")
            return Subscriptions.TryGetValue(query["reference"] ?? "", out var s)
                ? Json(HttpStatusCode.OK, new JsonObject { ["subscription"] = s.DeepClone() })
                : new HttpResponseMessage(HttpStatusCode.NotFound) { Content = new StringContent("") };

        if (request.Method == HttpMethod.Post && path == "/subscriptions.json")
        {
            Interlocked.Increment(ref SubscriptionPosts);
            SubscriptionPostBodies.Enqueue(body!);
            if (RejectSubscriptionsWith is { } why)
                return Json(HttpStatusCode.UnprocessableEntity, new JsonObject { ["errors"] = new JsonArray(why) });

            var input = JsonNode.Parse(body!)!["subscription"]!;
            var reference = (string)input["reference"]!;
            var customerId = (int)input["customer_id"]!;
            var handle = (string)input["product_handle"]!;
            var product = Products.First(p => p.Handle == handle);
            var customer = Customers.Values.First(c => (int)c["id"]! == customerId);
            JsonObject subscription;
            lock (_writeLock)
            {
                subscription = new JsonObject
                {
                    ["id"] = Interlocked.Increment(ref _nextId),
                    ["state"] = "active",
                    ["reference"] = reference,
                    ["product_price_in_cents"] = product.PriceInCents,
                    ["currency"] = "USD",
                    ["current_period_started_at"] = "2026-12-12T06:45:44+05:00",
                    ["current_period_ends_at"] = "2027-01-12T06:45:44+05:00",
                    ["next_assessment_at"] = "2027-01-12T06:45:44+05:00",
                    ["created_at"] = "2026-12-12T06:45:44+05:00",
                    ["customer"] = customer.DeepClone(),
                    ["product"] = new JsonObject { ["handle"] = product.Handle, ["name"] = product.Name, ["interval"] = 1, ["interval_unit"] = "month" },
                };
                Subscriptions[reference] = subscription;
            }
            if (Interlocked.Decrement(ref DropSubscriptionPostsAfterLanding) >= 0)
                throw new HttpRequestException("connection reset after the write landed");
            return Json(HttpStatusCode.Created, new JsonObject { ["subscription"] = subscription.DeepClone() });
        }

        var segments = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (request.Method == HttpMethod.Get && segments.Length == 3 && segments[0] == "customers" && segments[2] == "subscriptions.json")
        {
            var id = int.Parse(segments[1]);
            var list = new JsonArray(Subscriptions.Values
                .Where(s => (int)s["customer"]!["id"]! == id)
                .Select(s => (JsonNode)new JsonObject { ["subscription"] = s.DeepClone() }).ToArray());
            return Json(HttpStatusCode.OK, list);
        }

        return new HttpResponseMessage(HttpStatusCode.NotImplemented) { Content = new StringContent($"FakeMaxio: no route for {request.Method} {path}") };
    }

    private HttpResponseMessage ProductsPage(int page, int perPage)
    {
        Interlocked.Increment(ref ProductPageReads);
        IEnumerable<JsonNode> items;
        if (EndlessProductPages)
        {
            items = Enumerable.Range(0, perPage).Select(i => (JsonNode)new JsonObject
            {
                ["product"] = Product($"filler-{page}-{i}", "Filler", 100, false),
            });
        }
        else
        {
            items = Products.Skip((page - 1) * perPage).Take(perPage)
                .Select(p => (JsonNode)new JsonObject { ["product"] = Product(p.Handle, p.Name, p.PriceInCents, p.RequireCreditCard) });
        }
        return Json(HttpStatusCode.OK, new JsonArray(items.ToArray()));
    }

    private JsonObject Product(string handle, string name, long price, bool requireCard) => new()
    {
        ["id"] = handle.GetHashCode() & 0xFFFFFF,
        ["handle"] = handle,
        ["name"] = name,
        ["price_in_cents"] = price,
        ["interval"] = 1,
        ["interval_unit"] = "month",
        ["require_credit_card"] = requireCard,
    };

    private static HttpResponseMessage Json(HttpStatusCode status, JsonNode node) => Json(status, node.ToJsonString());

    private static HttpResponseMessage Json(HttpStatusCode status, string json) =>
        new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
}
