using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using Microsoft.eShopWeb.PublicApi.Maxio;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace Microsoft.eShopWeb.UnitTests.PublicApi.Maxio;

/// <summary>A tiny in-memory Maxio: stateful, so repeated calls behave like the real provider.</summary>
internal sealed class FakeMaxio : HttpMessageHandler
{
    private readonly object _gate = new();
    public List<(HttpMethod Method, string Path)> Calls { get; } = new();
    public List<JsonObject> Customers { get; } = new();
    public List<JsonObject> Subscriptions { get; } = new();
    public bool DropFirstSubscriptionResponse { get; set; }
    private bool _dropped;

    private static JsonObject Product(string handle) => new() { ["handle"] = handle, ["name"] = handle, ["price_in_cents"] = handle == "pro" ? 29900 : 2900, ["interval"] = 1, ["interval_unit"] = "month" };

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        lock (_gate)
        {
            var path = request.RequestUri!.AbsolutePath;
            Calls.Add((request.Method, path));
            var body = request.Content is null ? null : JsonNode.Parse(request.Content.ReadAsStringAsync(ct).Result)?.AsObject();

            if (path.EndsWith("/products.json"))
                return Json(HttpStatusCode.OK, new JsonArray(
                    new JsonObject { ["product"] = Product("pro") }, new JsonObject { ["product"] = Product("basic") }));

            if (path.EndsWith("/customers/lookup.json"))
            {
                var reference = System.Web.HttpUtility.ParseQueryString(request.RequestUri.Query)["reference"];
                var c = Customers.FirstOrDefault(x => (string?)x["reference"] == reference);
                return c is null ? Json(HttpStatusCode.NotFound, new JsonObject()) : Json(HttpStatusCode.OK, new JsonObject { ["customer"] = c.DeepClone() });
            }
            if (request.Method == HttpMethod.Post && path.EndsWith("/customers.json"))
            {
                var c = body!["customer"]!.AsObject().DeepClone().AsObject();
                c["id"] = 100 + Customers.Count;
                Customers.Add(c);
                return Json(HttpStatusCode.Created, new JsonObject { ["customer"] = c.DeepClone() });
            }
            if (path.EndsWith("/subscriptions.json") && path.Contains("/customers/"))
            {
                var id = int.Parse(path.Split('/')[^2]);
                return Json(HttpStatusCode.OK, new JsonArray(Subscriptions.Where(s => (int)s["customer"]!["id"]! == id)
                    .Select(s => (JsonNode)new JsonObject { ["subscription"] = s.DeepClone() }).ToArray()));
            }
            if (request.Method == HttpMethod.Post && path.EndsWith("/subscriptions.json"))
            {
                var req = body!["subscription"]!;
                var sub = new JsonObject
                {
                    ["id"] = 500 + Subscriptions.Count, ["state"] = "active", ["reference"] = (string?)req["reference"],
                    ["product"] = Product((string)req["product_handle"]!), ["customer"] = new JsonObject { ["id"] = (int)req["customer_id"]! },
                };
                Subscriptions.Add(sub);
                if (DropFirstSubscriptionResponse && !_dropped) { _dropped = true; throw new HttpRequestException("connection reset"); }
                return Json(HttpStatusCode.OK, new JsonObject { ["subscription"] = sub.DeepClone() });
            }
            if (request.Method == HttpMethod.Post && path.EndsWith("/migrations.json"))
            {
                var id = int.Parse(path.Split('/')[^2]);
                var sub = Subscriptions.First(s => (int)s["id"]! == id);
                sub["product"] = Product((string)body!["migration"]!["product_handle"]!);
                return Json(HttpStatusCode.OK, new JsonObject { ["subscription"] = sub.DeepClone() });
            }
            if (request.Method == HttpMethod.Delete)
            {
                var id = int.Parse(Path.GetFileNameWithoutExtension(path));
                var sub = Subscriptions.First(s => (int)s["id"]! == id);
                sub["state"] = "canceled";
                return Json(HttpStatusCode.OK, new JsonObject { ["subscription"] = sub.DeepClone() });
            }
            return Json(HttpStatusCode.NotFound, new JsonObject());
        }
    }

    private static Task<HttpResponseMessage> Json(HttpStatusCode status, JsonNode node) =>
        Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent(node.ToJsonString(), Encoding.UTF8, "application/json") });
}

public class SubscriptionServiceTests
{
    private static (SubscriptionService Service, FakeMaxio Fake) Create()
    {
        var fake = new FakeMaxio();
        var client = new MaxioAdvancedBillingClient(new HttpClient(fake),
            new MaxioAdvancedBillingClientOptions
            {
                BasicAuth = new BasicAuthCredentials { Username = "test", Password = "x" },
                Server = { Production = { Us = { BaseUrl = "https://maxio.test" } } },
            });
        var options = Options.Create(new MaxioOptions { ApiKey = "test", Subdomain = "s", ProductFamilyHandle = "fam" });
        return (new SubscriptionService(client, new Converge(), options, NullLogger<SubscriptionService>.Instance), fake);
    }

    [Fact]
    public async Task ConcurrentSubscribe_CreatesOneCustomerAndOneSubscription()
    {
        var (service, fake) = Create();
        var results = await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => service.SubscribeAsync("Shopper@Example.com", "pro", default)));

        Assert.Single(fake.Customers);
        Assert.Single(fake.Subscriptions);
        Assert.All(results, r => { Assert.Equal("pro", r.PlanHandle); Assert.Equal("active", r.State); });
        Assert.Single(results.Select(r => r.SubscriptionId).Distinct());
    }

    [Fact]
    public async Task Subscribe_DroppedResponse_IsSettledByFindingTheRecord()
    {
        var (service, fake) = Create();
        fake.DropFirstSubscriptionResponse = true;

        var result = await service.SubscribeAsync("shopper@example.com", "pro", default);

        Assert.Equal("active", result.State);
        Assert.Single(fake.Subscriptions);
        Assert.Equal(1, fake.Calls.Count(c => c.Method == HttpMethod.Post && c.Path.EndsWith("/subscriptions.json")));
    }

    [Fact]
    public async Task Subscribe_UnknownPlan_IsRejectedBeforeAnyWrite()
    {
        var (service, fake) = Create();
        var ex = await Assert.ThrowsAsync<SubscriptionException>(() => service.SubscribeAsync("shopper@example.com", "nope", default));
        Assert.Equal(400, ex.StatusCode);
        Assert.DoesNotContain(fake.Calls, c => c.Method == HttpMethod.Post);
    }

    [Fact]
    public async Task SwitchThenCancel_MovesPlanAndEndsSubscription()
    {
        var (service, fake) = Create();
        var sub = await service.SubscribeAsync("shopper@example.com", "pro", default);

        var switched = await service.SwitchPlanAsync("shopper@example.com", sub.SubscriptionId, "basic", default);
        Assert.Equal("basic", switched.PlanHandle);
        var again = await service.SwitchPlanAsync("shopper@example.com", sub.SubscriptionId, "basic", default);
        Assert.Equal("basic", again.PlanHandle);
        Assert.Equal(1, fake.Calls.Count(c => c.Path.EndsWith("/migrations.json")));

        var canceled = await service.CancelAsync("shopper@example.com", sub.SubscriptionId, default);
        Assert.Equal("canceled", canceled.State);
        var repeated = await service.CancelAsync("shopper@example.com", sub.SubscriptionId, default);
        Assert.Equal("canceled", repeated.State);
        Assert.Equal(1, fake.Calls.Count(c => c.Method == HttpMethod.Delete));
    }

    [Fact]
    public async Task SwitchOrCancel_AnotherUsersSubscription_IsNotFound()
    {
        var (service, fake) = Create();
        var sub = await service.SubscribeAsync("owner@example.com", "pro", default);
        await service.SubscribeAsync("other@example.com", "basic", default);

        var ex1 = await Assert.ThrowsAsync<SubscriptionException>(() => service.CancelAsync("other@example.com", sub.SubscriptionId, default));
        var ex2 = await Assert.ThrowsAsync<SubscriptionException>(() => service.SwitchPlanAsync("other@example.com", sub.SubscriptionId, "basic", default));
        Assert.Equal(404, ex1.StatusCode);
        Assert.Equal(404, ex2.StatusCode);
        Assert.DoesNotContain(fake.Calls, c => c.Method == HttpMethod.Delete || c.Path.EndsWith("/migrations.json"));
    }

    [Fact]
    public async Task MySubscriptions_WithoutCustomer_IsEmptyAndCreatesNothing()
    {
        var (service, fake) = Create();
        Assert.Empty(await service.GetSubscriptionsAsync("new@example.com", default));
        Assert.Empty(fake.Customers);
    }
}

public class MaxioOptionsValidatorTests
{
    private readonly MaxioOptionsValidator _validator = new();

    [Fact]
    public void MissingValues_Fail_NamingKeysOnly()
    {
        var result = _validator.Validate(null, new MaxioOptions { ApiKey = " " });
        Assert.True(result.Failed);
        Assert.Contains("Maxio:ApiKey", result.FailureMessage);
        Assert.Contains("Maxio:ProductFamilyHandle", result.FailureMessage);
    }

    [Fact]
    public void BaseUrl_MustBeAbsolute_WhenSet()
    {
        Assert.True(_validator.Validate(null, new MaxioOptions { ApiKey = "k", Subdomain = "s", ProductFamilyHandle = "f", BaseUrl = "not a url" }).Failed);
        Assert.True(_validator.Validate(null, new MaxioOptions { ApiKey = "k", Subdomain = "s", ProductFamilyHandle = "f", BaseUrl = "https://x.test" }).Succeeded);
    }
}
