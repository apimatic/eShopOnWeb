using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.eShopWeb.ApplicationCore.Billing;
using Microsoft.eShopWeb.ApplicationCore.Constants;
using Microsoft.eShopWeb.PublicApi.AuthEndpoints;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class SubscriptionFlowTests
{
    [TestMethod]
    public async Task RequiresBearerAndScopesSubscriptionsToTheLoggedInAccount()
    {
        var maxio = new MaxioStub();
        using var host = CreateHost(maxio);
        using var shopper = host.CreateClient(new() { BaseAddress = new Uri("https://localhost") });
        using var other = host.CreateClient(new() { BaseAddress = new Uri("https://localhost") });
        var enrollment = new { planHandle = "monthly", firstName = "Test", lastName = "Shopper", customerId = 777 };

        Assert.AreEqual(HttpStatusCode.Unauthorized, (await shopper.GetAsync("api/subscription-plans")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await shopper.PostAsJsonAsync("api/subscriptions", enrollment)).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await shopper.GetAsync("api/my-subscriptions")).StatusCode);
        Assert.AreEqual(0, maxio.RequestCount);

        await LoginAsync(shopper, "demouser@microsoft.com");
        var plans = await shopper.GetFromJsonAsync<SubscriptionPlan[]>("api/subscription-plans");
        CollectionAssert.AreEqual(new[] { "monthly" }, plans!.Select(p => p.Handle).ToArray());
        Assert.AreEqual("EUR", plans![0].Currency);
        Assert.AreEqual(900L, plans[0].PriceInCents);
        Assert.AreEqual(HttpStatusCode.NotFound, (await shopper.PostAsJsonAsync("api/subscriptions", new { planHandle = "archived" })).StatusCode);
        Assert.AreEqual(HttpStatusCode.BadRequest, (await shopper.PostAsJsonAsync("api/subscriptions", new { planHandle = "monthly" })).StatusCode);
        Assert.AreEqual(0, maxio.CustomerCreates);

        using var first = await shopper.PostAsJsonAsync("api/subscriptions", enrollment);
        Assert.AreEqual(HttpStatusCode.Created, first.StatusCode);
        var subscription = await first.Content.ReadFromJsonAsync<ShopperSubscription>();
        Assert.IsNotNull(subscription);
        Assert.AreEqual(650L, subscription!.PriceInCents, "Use the subscribed price, not the catalog's current price.");
        Assert.AreEqual("active", subscription.State);
        Assert.AreEqual(DateTimeOffset.Parse("2027-01-18T00:00:00Z"), subscription.NextBillingAt);
        using var repeat = await shopper.PostAsJsonAsync("api/subscriptions", new { planHandle = "monthly" });
        Assert.AreEqual(HttpStatusCode.OK, repeat.StatusCode);
        Assert.AreEqual(subscription, await repeat.Content.ReadFromJsonAsync<ShopperSubscription>());
        Assert.AreEqual(1, maxio.CustomerCreates);
        Assert.AreEqual(1, maxio.SubscriptionCreates);

        var mine = await shopper.GetFromJsonAsync<ShopperSubscription[]>("api/my-subscriptions");
        CollectionAssert.AreEqual(new[] { subscription }, mine);
        await LoginAsync(other, "admin@microsoft.com");
        var others = await other.GetFromJsonAsync<ShopperSubscription[]>("api/my-subscriptions?customerId=73");
        Assert.AreEqual(0, others!.Length);
    }

    [TestMethod]
    public async Task ReconcilesAReferenceConflictByReadingTheWinningSubscription()
    {
        var maxio = new MaxioStub { ReturnConflictOnCreate = true };
        using var host = CreateHost(maxio);
        using var shopper = host.CreateClient(new() { BaseAddress = new Uri("https://localhost") });
        await LoginAsync(shopper, "demouser@microsoft.com");
        using var result = await shopper.PostAsJsonAsync("api/subscriptions",
            new { planHandle = "monthly", firstName = "Test", lastName = "Shopper" });
        Assert.AreEqual(HttpStatusCode.OK, result.StatusCode);
        var subscription = await result.Content.ReadFromJsonAsync<ShopperSubscription>();
        Assert.AreEqual(104L, subscription!.Id);
        Assert.AreEqual("active", subscription.State);
        Assert.IsNotNull(subscription.NextBillingAt);
        Assert.AreEqual(1, maxio.SubscriptionCreates);
    }

    [TestMethod]
    public async Task RefusesNonTestSitesInDevelopment()
    {
        var maxio = new MaxioStub { TestSite = false };
        using var host = CreateHost(maxio);
        using var shopper = host.CreateClient(new() { BaseAddress = new Uri("https://localhost") });
        await LoginAsync(shopper, "demouser@microsoft.com");
        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, (await shopper.GetAsync("api/subscription-plans")).StatusCode);
        Assert.AreEqual(1, maxio.RequestCount);
    }

    private static WebApplicationFactory<Program> CreateHost(MaxioStub maxio) => new WebApplicationFactory<Program>()
        .WithWebHostBuilder(builder => builder.UseEnvironment("Development").ConfigureAppConfiguration((_, config) =>
            config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["UseOnlyInMemoryDatabase"] = "true",
                ["Maxio:ApiKey"] = "fixture-only",
                ["Maxio:BaseUrl"] = "https://provider.invalid/api-prefix/",
                ["Maxio:Subdomain"] = "ignored",
                ["Maxio:ProductFamilyHandle"] = "sample-family"
            })).ConfigureTestServices(services => services.AddHttpClient("MaxioClient")
                .ConfigurePrimaryHttpMessageHandler(() => maxio)));

    private static async Task LoginAsync(HttpClient client, string username)
    {
        using var response = await client.PostAsJsonAsync("api/authenticate", new { username, password = AuthorizationConstants.DEFAULT_PASSWORD });
        response.EnsureSuccessStatusCode();
        var auth = await response.Content.ReadFromJsonAsync<AuthenticateResponse>();
        Assert.IsTrue(auth!.Result);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", auth.Token);
    }

    private sealed class MaxioStub : HttpMessageHandler
    {
        private string? _customerReference;
        private string? _subscriptionReference;
        private const string Product = """{"id":241,"handle":"monthly","name":"Monthly","price_in_cents":900,"interval":1,"interval_unit":"month","archived_at":null,"require_credit_card":false}""";
        private const string Archived = """{"id":242,"handle":"archived","archived_at":"2025-05-03T00:00:00Z"}""";
        private const string CardPlan = """{"id":243,"handle":"card-plan","require_credit_card":true}""";
        private string Customer => JsonSerializer.Serialize(new { customer = new { id = 73, reference = _customerReference } });
        private string Subscription(bool hasBillingDate = true) => JsonSerializer.Serialize(new
        {
            subscription = new
            {
                id = 104, reference = _subscriptionReference, customer = new { id = 73 },
                product = new { handle = "monthly", name = "Monthly" }, product_price_in_cents = 650,
                currency = "EUR", state = "active", next_assessment_at = hasBillingDate ? "2027-01-18T00:00:00Z" : null
            }
        });
        private int _successfulSubscriptionLookups;
        public bool TestSite { get; init; } = true;
        public bool ReturnConflictOnCreate { get; init; }
        public int RequestCount { get; private set; }
        public int CustomerCreates { get; private set; }
        public int SubscriptionCreates { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            RequestCount++;
            var uri = request.RequestUri!;
            Assert.AreEqual("provider.invalid", uri.Host);
            Assert.IsTrue(uri.AbsolutePath.StartsWith("/api-prefix/", StringComparison.Ordinal));
            Assert.AreEqual("Basic", request.Headers.Authorization?.Scheme);
            Assert.AreEqual("fixture-only:X", System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(request.Headers.Authorization!.Parameter!)));
            var path = uri.AbsolutePath[12..];
            switch (path)
            {
                case "site.json":
                    return Respond(TestSite ? """{"site":{"currency":"EUR","test":true}}""" : """{"site":{"currency":"EUR","test":false}}""");
                case "product_families/handle:sample-family/products.json":
                    Assert.IsTrue(uri.Query.Contains("include_archived=true"));
                    if (uri.Query.Contains("&page=1")) return Respond($$"""[{"product":{{Archived}}},{"product":{{CardPlan}}}]""");
                    if (uri.Query.Contains("&page=2")) return Respond($$"""[{"product":{{Product}}}]""");
                    return Respond("[]");
                case "customers/lookup.json":
                    return _customerReference != null && uri.Query == "?reference=" + _customerReference ? Respond(Customer) : Respond("{}", HttpStatusCode.NotFound);
                case "subscriptions/lookup.json":
                    if (_subscriptionReference is null || uri.Query != "?reference=" + _subscriptionReference)
                    {
                        return Respond("{}", HttpStatusCode.NotFound);
                    }
                    return Respond(Subscription(hasBillingDate: !ReturnConflictOnCreate || _successfulSubscriptionLookups++ > 0));
                case "customers.json":
                    Assert.AreEqual(HttpMethod.Post, request.Method);
                    using (var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken)))
                    {
                        var customer = body.RootElement.GetProperty("customer");
                        Assert.AreEqual("demouser@microsoft.com", customer.GetProperty("email").GetString());
                        Assert.AreEqual("Test", customer.GetProperty("first_name").GetString());
                        _customerReference = customer.GetProperty("reference").GetString();
                    }
                    CustomerCreates++;
                    return Respond(Customer, HttpStatusCode.Created);
                case "subscriptions.json" when request.Method == HttpMethod.Get:
                    Assert.IsTrue(uri.Query.Contains("customer_id=73"));
                    return Respond(_subscriptionReference != null && uri.Query.Contains("&page=1") ? $"[{Subscription()}]" : "[]");
                case "subscriptions.json":
                    using (var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken)))
                    {
                        var subscription = body.RootElement.GetProperty("subscription");
                        Assert.AreEqual(73, subscription.GetProperty("customer_id").GetInt32());
                        Assert.AreEqual(241, subscription.GetProperty("product_id").GetInt32());
                        Assert.AreEqual("remittance", subscription.GetProperty("payment_collection_method").GetString());
                        _subscriptionReference = subscription.GetProperty("reference").GetString();
                    }
                    SubscriptionCreates++;
                    return ReturnConflictOnCreate ? Respond("{}", HttpStatusCode.UnprocessableEntity) : Respond(Subscription(), HttpStatusCode.Created);
                default:
                    throw new InvalidOperationException("Unexpected Maxio route: " + path);
            }
        }

        private static HttpResponseMessage Respond(string json, HttpStatusCode status = HttpStatusCode.OK) =>
            new(status) { Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json") };
    }
}
