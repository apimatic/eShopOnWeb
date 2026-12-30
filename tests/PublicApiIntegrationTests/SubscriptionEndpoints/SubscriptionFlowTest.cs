using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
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
public class SubscriptionFlowTest
{
    [TestMethod]
    public async Task ConcurrentEnrollmentUsesOneCustomerAndSubscriptionAndIsScopedToTheToken()
    {
        using var provider = new SandboxHandler();
        using var factory = CreateFactory(provider);
        using var shopper = CreateHttpsClient(factory);
        using var otherUser = CreateHttpsClient(factory);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await shopper.GetAsync("api/subscription-plans")).StatusCode);
        await AuthenticateAsync(shopper, "demouser@microsoft.com");
        await AuthenticateAsync(otherUser, "admin@microsoft.com");

        var offers = await shopper.GetFromJsonAsync<SubscriptionPlansResponse>("api/subscription-plans");
        Assert.AreEqual("test-plan", offers!.Plans[0].Handle);
        Assert.AreEqual(1, offers.Plans.Count);
        var invalid = await shopper.PostAsJsonAsync("api/subscriptions", new SubscribeRequest("archived"));
        Assert.AreEqual(HttpStatusCode.BadRequest, invalid.StatusCode);
        Assert.AreEqual(0, provider.CustomerWrites);

        var responses = await Task.WhenAll(SubscribeAsync(shopper), SubscribeAsync(shopper));
        Assert.AreEqual(responses[0].Id, responses[1].Id);
        Assert.AreEqual(1, provider.CustomerWrites);
        Assert.AreEqual(1, provider.SubscriptionWrites);
        Assert.AreEqual("active", responses[0].State);
        Assert.AreEqual<long?>(1234L, responses[0].PriceInCents);
        Assert.IsNotNull(responses[0].NextBillingAt);

        var mine = await shopper.GetFromJsonAsync<MySubscriptionsResponse>("api/my-subscriptions");
        var others = await otherUser.GetFromJsonAsync<MySubscriptionsResponse>("api/my-subscriptions");
        Assert.AreEqual(responses[0], mine!.Subscriptions[0]);
        Assert.AreEqual(1, mine.Subscriptions.Count);
        Assert.AreEqual(0, others!.Subscriptions.Count);
    }

    [TestMethod]
    public async Task ReconcilesBothWritesWhenMaxioCommitsBeforeTheConnectionDrops()
    {
        using var provider = new SandboxHandler(dropWriteResponses: true);
        using var factory = CreateFactory(provider);
        using var shopper = CreateHttpsClient(factory);
        await AuthenticateAsync(shopper, "demouser@microsoft.com");

        var first = await SubscribeAsync(shopper);
        var second = await SubscribeAsync(shopper);

        Assert.AreEqual(first, second);
        Assert.AreEqual(1, provider.CustomerWrites);
        Assert.AreEqual(1, provider.SubscriptionWrites);
    }

    private static WebApplicationFactory<Program> CreateFactory(HttpMessageHandler provider) =>
        new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Development");
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Maxio:ApiKey"] = "test-api-key",
                ["Maxio:Subdomain"] = "should-not-be-used",
                ["Maxio:ProductFamilyHandle"] = "test-family",
                ["Maxio:BaseUrl"] = "https://maxio.example.test/test-prefix"
            }));
            builder.ConfigureServices(services =>
            {
                var identityDatabase = Guid.NewGuid().ToString();
                services.RemoveAll<DbContextOptions<AppIdentityDbContext>>();
                services.AddDbContext<AppIdentityDbContext>(options => options.UseInMemoryDatabase(identityDatabase));
                services.AddHttpClient(nameof(MaxioAdvancedBillingClient))
                    .ConfigurePrimaryHttpMessageHandler(() => provider);
            });
        });

    private static HttpClient CreateHttpsClient(WebApplicationFactory<Program> factory) =>
        factory.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });

    private static async Task AuthenticateAsync(HttpClient client, string username)
    {
        var response = await client.PostAsJsonAsync("api/authenticate", new AuthenticateRequest
        {
            Username = username,
            Password = AuthorizationConstants.DEFAULT_PASSWORD
        });
        var authentication = await response.Content.ReadFromJsonAsync<AuthenticateResponse>();
        Assert.IsTrue(authentication!.Result);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", authentication.Token);
    }

    private static async Task<SubscriptionDetails> SubscribeAsync(HttpClient client)
    {
        using var response = await client.PostAsJsonAsync("api/subscriptions", new SubscribeRequest("test-plan"));
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, await response.Content.ReadAsStringAsync());
        return (await response.Content.ReadFromJsonAsync<SubscriptionDetails>())!;
    }

    private sealed class SandboxHandler(bool dropWriteResponses = false) : HttpMessageHandler
    {
        private int _customerWrites;
        private int _subscriptionWrites;
        private volatile string? _customerReference;
        private volatile string? _subscriptionReference;

        public int CustomerWrites => _customerWrites;
        public int SubscriptionWrites => _subscriptionWrites;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            const string prefix = "/test-prefix";
            var uri = request.RequestUri!;
            Assert.AreEqual("maxio.example.test", uri.Host);
            Assert.IsTrue(uri.AbsolutePath.StartsWith(prefix, StringComparison.Ordinal));
            Assert.AreEqual("Basic", request.Headers.Authorization?.Scheme);

            var path = Uri.UnescapeDataString(uri.AbsolutePath[prefix.Length..]);
            var query = Uri.UnescapeDataString(uri.Query);
            if (request.Method == HttpMethod.Get)
            {
                return path switch
                {
                    "/site.json" => Json("""{"site":{"id":7,"currency":"USD","test":true,"relationship_invoicing_enabled":true}}"""),
                    "/product_families/handle:test-family/products.json" =>
                        Json("""
                            [
                              {"product":{"handle":"test-plan","name":"Test Plan","price_in_cents":1234,"interval":1,"interval_unit":"month"}},
                              {"product":{"handle":"archived","name":"Archived","price_in_cents":1234,"interval":1,"interval_unit":"month","archived_at":"2026-01-01T00:00:00Z"}}
                            ]
                            """),
                    "/customers/lookup.json" when _customerReference is { } customer && query == $"?reference={customer}" =>
                        Json($$$"""{"customer":{"id":11,"reference":"{{{customer}}}"}}"""),
                    "/subscriptions/lookup.json" when _subscriptionReference is { } subscription && query == $"?reference={subscription}" =>
                        Json(Subscription(subscription)),
                    "/customers/11/subscriptions.json" when _subscriptionReference is { } subscription =>
                        Json("[" + Subscription(subscription) + "]"),
                    "/customers/11/subscriptions.json" => Json("[]"),
                    "/customers/lookup.json" or "/subscriptions/lookup.json" => new HttpResponseMessage(HttpStatusCode.NotFound),
                    _ => throw new AssertFailedException($"Unexpected GET {path}")
                };
            }

            using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken));
            await Task.Delay(100, cancellationToken);
            switch (path)
            {
                case "/customers.json":
                    Interlocked.Increment(ref _customerWrites);
                    var customer = body.RootElement.GetProperty("customer");
                    _customerReference = customer.GetProperty("reference").GetString();
                    return WriteResponse($$$"""{"customer":{"id":11,"reference":"{{{_customerReference}}}"}}""");
                case "/subscriptions.json":
                    Interlocked.Increment(ref _subscriptionWrites);
                    var subscription = body.RootElement.GetProperty("subscription");
                    Assert.AreEqual("test-plan", subscription.GetProperty("product_handle").GetString());
                    Assert.AreEqual(11, subscription.GetProperty("customer_id").GetInt32());
                    Assert.AreEqual("remittance", subscription.GetProperty("payment_collection_method").GetString());
                    _subscriptionReference = subscription.GetProperty("reference").GetString();
                    return WriteResponse($$$"""
                        {"subscription":{"id":21,"reference":"{{{_subscriptionReference}}}","customer":{"id":11},
                         "product":{"handle":"test-plan","name":"Test Plan"},"product_price_in_cents":1234,
                         "currency":"USD","state":"pending"}}
                        """);
                default:
                    throw new AssertFailedException($"Unexpected POST {path}");
            }
        }

        private HttpResponseMessage WriteResponse(string body) =>
            dropWriteResponses ? throw new HttpRequestException("Simulated connection loss after commit.") : Json(body);

        private static HttpResponseMessage Json(string body) =>
            new(HttpStatusCode.OK) { Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json") };

        private static string Subscription(string reference) =>
            $$$"""
                {"subscription":{"id":21,"reference":"{{{reference}}}","customer":{"id":11},
                 "product":{"handle":"test-plan","name":"Test Plan"},"product_price_in_cents":1234,
                 "currency":"USD","state":"active","next_assessment_at":"2027-02-01T00:00:00Z"}}
                """;
    }
}
