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
using Microsoft.eShopWeb.ApplicationCore.Constants;
using Microsoft.eShopWeb.PublicApi.AuthEndpoints;
using Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class SubscribeEndpointTest
{
    [TestMethod]
    public async Task RetryFindsSubscriptionWhenMaxioCommittedButTheResponseFailed()
    {
        var provider = new MaxioHandler();
        using var application = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Maxio:ApiKey"] = "placeholder",
                ["Maxio:Subdomain"] = "unused",
                ["Maxio:ProductFamilyHandle"] = "test-family",
                ["Maxio:BaseUrl"] = "https://billing.example.test/prefix"
            }));
            builder.ConfigureServices(services => services.AddHttpClient("MaxioClient")
                .ConfigurePrimaryHttpMessageHandler(() => provider));
        });
        using var client = application.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });
        using var login = await client.PostAsJsonAsync("/api/authenticate", new
        {
            Username = "demouser@microsoft.com",
            Password = AuthorizationConstants.DEFAULT_PASSWORD
        });
        login.EnsureSuccessStatusCode();
        var authentication = await login.Content.ReadFromJsonAsync<AuthenticateResponse>();
        Assert.IsTrue(authentication?.Result);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", authentication!.Token);

        var request = new SubscribeRequest("test-plan");
        using var failed = await client.PostAsJsonAsync("/api/subscriptions", request);
        Assert.AreEqual(HttpStatusCode.BadGateway, failed.StatusCode);
        using var replay = await client.PostAsJsonAsync("/api/subscriptions", request);
        Assert.AreEqual(HttpStatusCode.OK, replay.StatusCode);
        var subscription = await replay.Content.ReadFromJsonAsync<AccountSubscription>();
        Assert.AreEqual(41L, subscription?.Id);
        Assert.AreEqual(5000L, subscription?.PriceInCents);
        Assert.AreEqual(1, provider.CustomerCreates);
        Assert.AreEqual(1, provider.SubscriptionCreates);
    }

    private sealed class MaxioHandler : HttpMessageHandler
    {
        private static readonly object Product = new
        {
            handle = "test-plan", name = "Test plan", price_in_cents = 5000, interval = 1, interval_unit = "month",
            require_credit_card = false, product_family = new { handle = "test-family" }
        };

        private string? _customerReference;
        private string? _subscriptionReference;
        public int CustomerCreates { get; private set; }
        public int SubscriptionCreates { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Assert.AreEqual("billing.example.test", request.RequestUri?.Host);
            Assert.AreEqual("Basic", request.Headers.Authorization?.Scheme);
            switch (request.RequestUri?.AbsolutePath)
            {
                case "/prefix/product_families/handle:test-family/products.json":
                    return Reply(new[] { new { product = Product } });
                case "/prefix/site.json":
                    return Reply(new { site = new { currency = "USD", relationship_invoicing_enabled = true } });
                case "/prefix/customers/lookup.json":
                    return _customerReference is null ? new(HttpStatusCode.NotFound) : Reply(CustomerResponse());
                case "/prefix/customers.json" when request.Method == HttpMethod.Post:
                    CustomerCreates++;
                    using (var customer = await request.Content!.ReadFromJsonAsync<JsonDocument>(cancellationToken))
                    {
                        _customerReference = customer!.RootElement.GetProperty("customer").GetProperty("reference").GetString();
                    }

                    return Reply(CustomerResponse(), HttpStatusCode.Created);
                case "/prefix/subscriptions/lookup.json":
                    return _subscriptionReference is null ? new(HttpStatusCode.NotFound) : Reply(new
                    {
                        subscription = new
                        {
                            id = 41, reference = _subscriptionReference, state = "active", product_price_in_cents = 5000,
                            currency = "USD", customer = new { id = 10 }, product = Product
                        }
                    });
                case "/prefix/subscriptions.json" when request.Method == HttpMethod.Post:
                    SubscriptionCreates++;
                    using (var signup = await request.Content!.ReadFromJsonAsync<JsonDocument>(cancellationToken))
                    {
                        var body = signup!.RootElement.GetProperty("subscription");
                        Assert.AreEqual("remittance", body.GetProperty("payment_collection_method").GetString());
                        Assert.AreEqual(10, body.GetProperty("customer_id").GetInt32());
                        _subscriptionReference = body.GetProperty("reference").GetString();
                    }

                    return new HttpResponseMessage(HttpStatusCode.BadGateway);
                default:
                    throw new InvalidOperationException($"Unexpected billing call to {request.RequestUri?.AbsolutePath}");
            }
        }

        private object CustomerResponse() => new { customer = new { id = 10, reference = _customerReference } };

        private static HttpResponseMessage Reply(object body, HttpStatusCode status = HttpStatusCode.OK) =>
            new(status) { Content = JsonContent.Create(body) };
    }
}
