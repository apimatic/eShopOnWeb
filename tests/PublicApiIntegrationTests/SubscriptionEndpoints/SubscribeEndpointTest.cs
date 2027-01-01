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
using Microsoft.eShopWeb.ApplicationCore.Constants;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class SubscribeEndpointTest
{
    [TestMethod]
    public async Task RecoversCommittedSignupWhenMaxioResponseIsLost()
    {
        var maxio = new MaxioHandler();
        using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(web =>
        {
            web.ConfigureAppConfiguration((_, configuration) => configuration.AddInMemoryCollection(
                new Dictionary<string, string?>
                {
                    ["Maxio:BaseUrl"] = "https://billing.example.test/billing",
                    ["Maxio:ApiKey"] = "test-key",
                    ["Maxio:ProductFamilyHandle"] = "test-family"
                }));
            web.ConfigureTestServices(services => services.AddHttpClient("MaxioClient")
                .ConfigurePrimaryHttpMessageHandler(() => maxio));
        });
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });
        using var login = await client.PostAsJsonAsync("/api/authenticate", new
        {
            username = "demouser@microsoft.com",
            password = AuthorizationConstants.DEFAULT_PASSWORD
        });
        login.EnsureSuccessStatusCode();
        var auth = await login.Content.ReadFromJsonAsync<JsonElement>();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", auth.GetProperty("token").GetString());

        var request = new { planHandle = "test-plan" };
        using var first = await client.PostAsJsonAsync("/api/subscriptions", request);
        using var replay = await client.PostAsJsonAsync("/api/subscriptions", request);
        Assert.AreEqual(HttpStatusCode.OK, first.StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, replay.StatusCode);
        foreach (var response in new[] { first, replay })
        {
            var body = await response.Content.ReadFromJsonAsync<JsonElement>();
            Assert.AreEqual(42, body.GetProperty("subscription").GetProperty("id").GetInt32());
        }

        Assert.AreEqual(1, maxio.SubscriptionPosts);
    }

    private sealed class MaxioHandler : HttpMessageHandler
    {
        private string? _customerReference;
        private string? _subscriptionReference;
        private object? _createdSubscription;

        public int SubscriptionPosts { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var uri = request.RequestUri!;
            Assert.AreEqual("billing.example.test", uri.Host);
            Assert.AreEqual("Basic", request.Headers.Authorization?.Scheme);

            switch (uri.AbsolutePath)
            {
                case "/billing/site.json":
                    return Ok(new { site = new { currency = "USD", relationship_invoicing_enabled = true } });
                case "/billing/product_families/handle:test-family/products.json":
                    return Ok(new[] { new { product = new { handle = "test-plan", name = "Test Plan", price_in_cents = 2900 } } });
                case "/billing/customers/lookup.json":
                    return new HttpResponseMessage(HttpStatusCode.NotFound);
                case "/billing/customers.json":
                    var customer = await request.Content!.ReadFromJsonAsync<JsonElement>(cancellationToken);
                    _customerReference = customer.GetProperty("customer").GetProperty("reference").GetString();
                    return Ok(new { customer = new { id = 17, reference = _customerReference } });
                case "/billing/subscriptions/lookup.json":
                    return _createdSubscription is not null && uri.Query == $"?reference={_subscriptionReference}"
                        ? Ok(_createdSubscription)
                        : new HttpResponseMessage(HttpStatusCode.NotFound);
                case "/billing/subscriptions.json":
                    SubscriptionPosts++;
                    var signup = await request.Content!.ReadFromJsonAsync<JsonElement>(cancellationToken);
                    var subscription = signup.GetProperty("subscription");
                    _subscriptionReference = subscription.GetProperty("reference").GetString();
                    Assert.AreEqual("remittance", subscription.GetProperty("payment_collection_method").GetString());
                    Assert.AreEqual("test-plan", subscription.GetProperty("product_handle").GetString());
                    Assert.AreEqual(17, subscription.GetProperty("customer_id").GetInt32());
                    Assert.IsFalse(string.IsNullOrWhiteSpace(signup.GetProperty("uniqueness_token").GetString()));
                    _createdSubscription = new
                    {
                        subscription = new
                        {
                            id = 42,
                            state = "active",
                            currency = "USD",
                            product_price_in_cents = 2900,
                            customer = new { id = 17, reference = _customerReference },
                            product = new { handle = "test-plan", name = "Test Plan" }
                        }
                    };
                    throw new HttpRequestException("Response lost after the billing service accepted signup.");
                default:
                    throw new AssertFailedException($"Unexpected billing request to {uri.AbsolutePath}");
            }
        }

        private static HttpResponseMessage Ok(object payload) =>
            new(HttpStatusCode.OK) { Content = JsonContent.Create(payload) };
    }
}
