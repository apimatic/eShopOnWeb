using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using MaxioAdvancedBilling;
using Microsoft.eShopWeb.Infrastructure.Billing.Maxio;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.UnitTests.Infrastructure.Billing.Maxio;

/// <summary>
/// An in-memory stand-in for the slice of the Maxio API the integration uses, behind the SDK's HttpClient seam.
/// It keeps real state (customers, subscriptions) so repeat/race behaviour can be asserted on what it holds.
/// </summary>
internal sealed class FakeMaxio : HttpMessageHandler
{
    private readonly object _lock = new();
    private int _nextId = 1000;

    public List<(HttpMethod Method, string Path)> Requests { get; } = new();
    public List<JsonObject> Customers { get; } = new();
    public List<JsonObject> Subscriptions { get; } = new();
    public List<JsonObject> Products { get; } = new();
    public bool RelationshipInvoicing { get; set; } = true;

    /// <summary>Runs after the fake has acted on a request; may replace the response or throw (a dropped connection).</summary>
    public Func<HttpRequestMessage, HttpResponseMessage, HttpResponseMessage>? AfterAct { get; set; }

    /// <summary>Delay applied to subscription creation, to widen race windows.</summary>
    public TimeSpan CreateSubscriptionDelay { get; set; } = TimeSpan.Zero;

    public FakeMaxio WithPlans(params (string Handle, long PriceInCents)[] plans)
    {
        foreach (var (handle, price) in plans)
            Products.Add(new JsonObject
            {
                ["id"] = NextId(),
                ["name"] = handle,
                ["handle"] = handle,
                ["price_in_cents"] = price,
                ["interval"] = 1,
                ["interval_unit"] = "month",
            });
        return this;
    }

    public int Count(HttpMethod method, string pathPrefix) =>
        Requests.Count(r => r.Method == method && r.Path.StartsWith(pathPrefix, StringComparison.Ordinal));

    public static Microsoft.eShopWeb.ApplicationCore.Billing.Subscriber Shopper(string userName = "demouser@microsoft.com") =>
        new(userName, userName);

    public MaxioSubscriptionBillingService CreateService(MaxioSettings? settings = null)
    {
        settings ??= new MaxioSettings
        {
            ApiKey = "unit-test-key",
            ProductFamilyHandle = "family",
            BaseUrl = "https://maxio.test",
        };
        var clientOptions = new MaxioAdvancedBillingClientOptions();
        MaxioServiceCollectionExtensions.ConfigureClient(clientOptions, settings);
        clientOptions.Retry = new MaxioAdvancedBilling.Core.Configuration.RetryOptions { MaxRetries = 0 };
        var client = new MaxioAdvancedBillingClient(new HttpClient(this) { Timeout = Timeout.InfiniteTimeSpan }, clientOptions);
        var options = Options.Create(settings);
        return new MaxioSubscriptionBillingService(client, options, new Converge(), new MaxioRequestGate(options),
            new MemoryCache(new MemoryCacheOptions()), NullLogger<MaxioSubscriptionBillingService>.Instance);
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var path = request.RequestUri!.AbsolutePath;
        var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
        lock (_lock) Requests.Add((request.Method, path));

        if (request.Method == HttpMethod.Post && path == "/subscriptions.json" && CreateSubscriptionDelay > TimeSpan.Zero)
            await Task.Delay(CreateSubscriptionDelay, cancellationToken);

        HttpResponseMessage response;
        lock (_lock) response = Act(request.Method, path, request.RequestUri.Query, body);
        response.RequestMessage = request;
        return AfterAct is null ? response : AfterAct(request, response);
    }

    private HttpResponseMessage Act(HttpMethod method, string path, string query, string? body)
    {
        var q = System.Web.HttpUtility.ParseQueryString(query);
        var segments = path.Trim('/').Split('/');

        if (method == HttpMethod.Get && path == "/site.json")
            return Json(new JsonObject { ["site"] = new JsonObject { ["id"] = 1, ["relationship_invoicing_enabled"] = RelationshipInvoicing } });

        if (method == HttpMethod.Get && segments is ["product_families", _, "products.json"])
        {
            var page = int.Parse(q["page"] ?? "1");
            var perPage = int.Parse(q["per_page"] ?? "20");
            var items = Products.Skip((page - 1) * perPage).Take(perPage).Select(p => (JsonNode)new JsonObject { ["product"] = p.DeepClone() });
            return Json(new JsonArray(items.ToArray()));
        }

        if (method == HttpMethod.Get && path == "/customers/lookup.json")
        {
            var customer = Customers.FirstOrDefault(c => (string?)c["reference"] == q["reference"]);
            return customer is null ? Status(HttpStatusCode.NotFound) : Json(new JsonObject { ["customer"] = customer.DeepClone() });
        }

        if (method == HttpMethod.Post && path == "/customers.json")
        {
            var sent = JsonNode.Parse(body!)!["customer"]!.AsObject();
            if (Customers.Any(c => (string?)c["reference"] == (string?)sent["reference"]))
                return Json(new JsonObject { ["errors"] = new JsonArray("Reference: must be unique - that value has been taken.") }, HttpStatusCode.UnprocessableEntity);
            var customer = (JsonObject)sent.DeepClone();
            customer["id"] = NextId();
            Customers.Add(customer);
            return Json(new JsonObject { ["customer"] = customer.DeepClone() }, HttpStatusCode.Created);
        }

        if (method == HttpMethod.Get && segments is ["customers", var customerId, "subscriptions.json"])
            return Json(new JsonArray(Subscriptions.Where(s => (int?)s["customer"]!["id"] == int.Parse(customerId))
                .Select(s => (JsonNode)new JsonObject { ["subscription"] = s.DeepClone() }).ToArray()));

        if (method == HttpMethod.Post && path == "/subscriptions.json")
        {
            var sent = JsonNode.Parse(body!)!["subscription"]!.AsObject();
            var reference = (string?)sent["reference"];
            if (reference is not null && Subscriptions.Any(s => (string?)s["reference"] == reference))
                return Json(new JsonObject { ["errors"] = new JsonArray("Reference: must be unique - that value has been taken.") }, HttpStatusCode.UnprocessableEntity);
            var product = Products.First(p => (string?)p["handle"] == (string?)sent["product_handle"]);
            var subscription = new JsonObject
            {
                ["id"] = NextId(),
                ["state"] = "active",
                ["reference"] = reference,
                ["payment_collection_method"] = (string?)sent["payment_collection_method"],
                ["product"] = product.DeepClone(),
                ["product_price_in_cents"] = (long?)product["price_in_cents"],
                ["currency"] = "USD",
                ["created_at"] = DateTimeOffset.UtcNow.ToString("O"),
                ["next_assessment_at"] = DateTimeOffset.UtcNow.AddMonths(1).ToString("O"),
                ["customer"] = new JsonObject { ["id"] = (int?)sent["customer_id"] },
            };
            Subscriptions.Add(subscription);
            return Json(new JsonObject { ["subscription"] = subscription.DeepClone() }, HttpStatusCode.Created);
        }

        if (segments is ["subscriptions", var file] && file.EndsWith(".json") && int.TryParse(file[..^5], out var id))
        {
            var subscription = Subscriptions.FirstOrDefault(s => (int?)s["id"] == id);
            if (subscription is null) return Status(HttpStatusCode.NotFound);

            if (method == HttpMethod.Put)
            {
                var handle = (string?)JsonNode.Parse(body!)!["subscription"]!["product_handle"];
                var product = Products.First(p => (string?)p["handle"] == handle);
                subscription["product"] = product.DeepClone();
                subscription["product_price_in_cents"] = (long?)product["price_in_cents"];
            }
            else if (method == HttpMethod.Delete)
            {
                if ((string?)subscription["state"] == "canceled")
                    return Json(new JsonObject { ["errors"] = new JsonArray("The subscription is already canceled") }, HttpStatusCode.UnprocessableEntity);
                subscription["state"] = "canceled";
                subscription["canceled_at"] = DateTimeOffset.UtcNow.ToString("O");
            }
            return Json(new JsonObject { ["subscription"] = subscription.DeepClone() });
        }

        if (method == HttpMethod.Get && path == "/subscriptions/lookup.json")
        {
            var subscription = Subscriptions.FirstOrDefault(s => (string?)s["reference"] == q["reference"]);
            return subscription is null ? Status(HttpStatusCode.NotFound) : Json(new JsonObject { ["subscription"] = subscription.DeepClone() });
        }

        return Status(HttpStatusCode.NotFound);
    }

    private int NextId() => Interlocked.Increment(ref _nextId);

    private static HttpResponseMessage Json(JsonNode node, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(node.ToJsonString(), Encoding.UTF8, "application/json") };

    private static HttpResponseMessage Status(HttpStatusCode status) =>
        new(status) { Content = new StringContent(string.Empty) };
}
