using System;
using System.Collections.Generic;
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
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Constants;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.PublicApi.AuthEndpoints;
using Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class SubscriptionBillingTest
{
    [TestMethod]
    public async Task ConcurrentRequestsRecoverBothWritesAfterLostResponses()
    {
        using var maxio = new BillingHandler();
        using var app = CreateApp(maxio);
        using var client = CreateClient(app);

        var anonymous = await client.GetAsync("/api/subscription-plans");
        Assert.AreEqual(HttpStatusCode.Unauthorized, anonymous.StatusCode);
        await SignInAsync(client, "demouser@microsoft.com");

        var plans = await client.GetFromJsonAsync<SubscriptionPlanDto[]>("/api/subscription-plans");
        Assert.AreEqual("example-plan", plans![0].Handle);
        Assert.AreEqual(2900L, plans[0].PriceInCents);
        var unlisted = await client.PostAsJsonAsync("/api/subscriptions", new { planHandle = "unlisted-plan" });
        Assert.AreEqual(HttpStatusCode.NotFound, unlisted.StatusCode);
        Assert.AreEqual(0, maxio.CustomerWrites);

        var responses = await Task.WhenAll(SubscribeAsync(client), SubscribeAsync(client));
        foreach (var response in responses)
        {
            response.EnsureSuccessStatusCode();
            var subscription = await response.Content.ReadFromJsonAsync<SubscriptionDto>();
            Assert.AreEqual(23, subscription!.Id);
            Assert.AreEqual("active", subscription.State);
            Assert.AreEqual(2900L, subscription.PriceInCents);
            Assert.IsNotNull(subscription.NextBillingDate);
        }
        Assert.AreEqual(1, maxio.CustomerWrites);
        Assert.AreEqual(1, maxio.SubscriptionWrites);

        var owned = await client.GetFromJsonAsync<SubscriptionDto[]>("/api/my-subscriptions");
        Assert.AreEqual(23, owned![0].Id);
        await SignInAsync(client, "admin@microsoft.com");
        var other = await client.GetFromJsonAsync<SubscriptionDto[]>("/api/my-subscriptions");
        Assert.AreEqual(0, other!.Length);
    }

    [TestMethod]
    public async Task UnresolvedWriteKeepsClaimUntilMaxioShowsTheSubscription()
    {
        using var maxio = new BillingHandler { HideSubscription = true };
        using var app = CreateApp(maxio);
        using var client = CreateClient(app);
        await SignInAsync(client, "demouser@microsoft.com");

        var first = await SubscribeAsync(client);
        var replay = await SubscribeAsync(client);
        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, first.StatusCode);
        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, replay.StatusCode);
        Assert.AreEqual(1, maxio.SubscriptionWrites);

        maxio.HideSubscription = false;
        var recovered = await SubscribeAsync(client);
        Assert.AreEqual(HttpStatusCode.OK, recovered.StatusCode);
        Assert.AreEqual(23, (await recovered.Content.ReadFromJsonAsync<SubscriptionDto>())!.Id);
        Assert.AreEqual(1, maxio.SubscriptionWrites);
    }

    private static WebApplicationFactory<Program> CreateApp(BillingHandler handler) =>
        new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.ConfigureAppConfiguration((_, configuration) =>
                configuration.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["UseOnlyInMemoryDatabase"] = "true",
                    ["Maxio:ApiKey"] = "test-placeholder",
                    ["Maxio:Subdomain"] = null,
                    ["Maxio:ProductFamilyHandle"] = "example-family",
                    ["Maxio:BaseUrl"] = "https://billing.example.test/gateway"
                }));
            var identityDatabase = Guid.NewGuid().ToString("N");
            builder.ConfigureTestServices(services =>
            {
                services.RemoveAll<DbContextOptions<AppIdentityDbContext>>();
                services.AddScoped(provider => new DbContextOptionsBuilder<AppIdentityDbContext>()
                    .UseInMemoryDatabase(identityDatabase)
                    .UseApplicationServiceProvider(provider)
                    .Options);
                services.AddHttpClient(MaxioAdvancedBilling.ServiceCollectionExtensions.HttpClientName)
                    .ConfigurePrimaryHttpMessageHandler(() => handler);
            });
        });

    private static HttpClient CreateClient(WebApplicationFactory<Program> app) =>
        app.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });

    private static async Task SignInAsync(HttpClient client, string username)
    {
        var response = await client.PostAsJsonAsync("/api/authenticate",
            new { username, password = AuthorizationConstants.DEFAULT_PASSWORD });
        response.EnsureSuccessStatusCode();
        var auth = await response.Content.ReadFromJsonAsync<AuthenticateResponse>();
        Assert.IsTrue(auth!.Result);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", auth.Token);
    }

    private static Task<HttpResponseMessage> SubscribeAsync(HttpClient client) =>
        client.PostAsJsonAsync("/api/subscriptions", new { planHandle = "example-plan" });

    private sealed class BillingHandler : HttpMessageHandler
    {
        private const string Product = """
            {"handle":"example-plan","name":"Example","price_in_cents":2900,"interval":1,"interval_unit":"month",
             "require_credit_card":false}
            """;

        private readonly object _gate = new();
        private string? _customerReference;
        private string? _subscriptionReference;

        public int CustomerWrites { get; private set; }
        public int SubscriptionWrites { get; private set; }
        public bool HideSubscription { get; set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(ct);
            var path = Uri.UnescapeDataString(request.RequestUri!.AbsolutePath);
            Assert.AreEqual("billing.example.test", request.RequestUri.Host);
            Assert.IsTrue(path.StartsWith("/gateway/", StringComparison.Ordinal));
            Assert.AreEqual("Basic", request.Headers.Authorization?.Scheme);

            lock (_gate)
            {
                if (request.Method == HttpMethod.Post)
                {
                    RecordWrite(path, body!);
                    throw new HttpRequestException("Simulated lost response after the write.");
                }

                var query = Microsoft.AspNetCore.WebUtilities.QueryHelpers.ParseQuery(request.RequestUri.Query);
                return path switch
                {
                    "/gateway/site.json" => Json("""{"site":{"currency":"USD","relationship_invoicing_enabled":true}}"""),
                    "/gateway/product_families/handle:example-family/products.json" =>
                        query["page"] == "1" ? Json($$"""[{"product":{{Product}}}]""") : Json("[]"),
                    "/gateway/customers/lookup.json" =>
                        _customerReference is not null && query["reference"] == _customerReference ? Json(Customer()) : Missing(),
                    "/gateway/subscriptions/lookup.json" => !HideSubscription && _subscriptionReference is not null
                        && query["reference"] == _subscriptionReference ? Json(Subscription()) : Missing(),
                    "/gateway/customers/17/subscriptions.json" =>
                        Json(HideSubscription || _subscriptionReference is null ? "[]" : $"[{Subscription()}]"),
                    _ => throw new InvalidOperationException($"Unexpected billing request path {path}")
                };
            }
        }

        private void RecordWrite(string path, string body)
        {
            using var json = JsonDocument.Parse(body);
            if (path == "/gateway/customers.json")
            {
                CustomerWrites++;
                _customerReference = json.RootElement.GetProperty("customer").GetProperty("reference").GetString();
                return;
            }

            Assert.AreEqual("/gateway/subscriptions.json", path);
            var enrollment = json.RootElement.GetProperty("subscription");
            Assert.AreEqual(17, enrollment.GetProperty("customer_id").GetInt32());
            Assert.AreEqual("example-plan", enrollment.GetProperty("product_handle").GetString());
            Assert.AreEqual("remittance", enrollment.GetProperty("payment_collection_method").GetString());
            _subscriptionReference = enrollment.GetProperty("reference").GetString();
            SubscriptionWrites++;
        }

        private string Customer() => $$"""{"customer":{"id":17,"reference":"{{_customerReference}}"} }""";

        private string Subscription() => $$"""
            {"subscription":{
                "id":23,"reference":"{{_subscriptionReference}}","customer":{"id":17},"product":{{Product}},
                "state":"active","currency":"USD","product_price_in_cents":2900,"next_assessment_at":"2030-01-01T00:00:00Z"
            } }
            """;

        private static HttpResponseMessage Missing() => Json("{}", HttpStatusCode.NotFound);

        private static HttpResponseMessage Json(string json, HttpStatusCode status = HttpStatusCode.OK) =>
            new(status) { Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json") };
    }
}
