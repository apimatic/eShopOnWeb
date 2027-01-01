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
using Microsoft.eShopWeb.PublicApi.Billing;
using Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class SubscribeEndpointTest
{
    [TestMethod]
    public async Task DuplicateProviderResponseReturnsExistingEnrollment()
    {
        using var provider = new MaxioHandler();
        using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["UseOnlyInMemoryDatabase"] = "true",
                ["Maxio:ApiKey"] = Guid.NewGuid().ToString("N"),
                ["Maxio:Subdomain"] = "ignored",
                ["Maxio:ProductFamilyHandle"] = "test-family",
                ["Maxio:BaseUrl"] = "https://billing.example.test/prefix"
            }));
            builder.ConfigureServices(services => services.AddHttpClient<MaxioClient>()
                .ConfigurePrimaryHttpMessageHandler(() => provider));
        });
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://localhost")
        });
        using var login = await client.PostAsJsonAsync("/api/authenticate", new AuthenticateRequest
        {
            Username = "demouser@microsoft.com",
            Password = AuthorizationConstants.DEFAULT_PASSWORD
        });
        login.EnsureSuccessStatusCode();
        var authentication = await login.Content.ReadFromJsonAsync<AuthenticateResponse>();
        Assert.IsFalse(string.IsNullOrWhiteSpace(authentication?.Token));
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", authentication!.Token);

        var request = new SubscribeRequest { ProductHandle = "test-plan" };
        using var duplicate = await client.PostAsJsonAsync("/api/subscriptions", request);
        using var replay = await client.PostAsJsonAsync("/api/subscriptions", request);

        Assert.AreEqual(HttpStatusCode.OK, duplicate.StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, replay.StatusCode);
        var subscription = await duplicate.Content.ReadFromJsonAsync<SubscriptionDto>();
        Assert.IsNotNull(subscription);
        Assert.AreEqual(73L, subscription.Id);
        Assert.AreEqual(1234L, subscription.PriceInCents);
        Assert.AreEqual(subscription, await replay.Content.ReadFromJsonAsync<SubscriptionDto>());
        Assert.AreEqual(1, provider.CustomerPosts);
        Assert.AreEqual(1, provider.SubscriptionPosts);
    }

    private sealed class MaxioHandler : HttpMessageHandler
    {
        private readonly object _product = new
        {
            name = "Test Plan", handle = "test-plan", price_in_cents = 1500,
            interval = 1, interval_unit = "month", require_credit_card = false
        };
        private string? _customerReference;
        private string? _subscriptionReference;

        public int CustomerPosts { get; private set; }
        public int SubscriptionPosts { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var address = request.RequestUri!;
            Assert.AreEqual("billing.example.test", address.Host);
            switch (address.AbsolutePath)
            {
                case "/prefix/site.json":
                    return Response(new { site = new { currency = "USD", relationship_invoicing_enabled = true } });
                case "/prefix/product_families/handle:test-family/products.json":
                    return Response(new[] { new { product = _product } });
                case "/prefix/customers/lookup.json":
                    return new HttpResponseMessage(HttpStatusCode.NotFound);
                case "/prefix/customers.json":
                    CustomerPosts++;
                    using (var body = await ReadRequestAsync(request, cancellationToken))
                    {
                        _customerReference = body.RootElement.GetProperty("customer").GetProperty("reference").GetString();
                    }

                    return Response(new { customer = new { id = 42, reference = _customerReference } });
                case "/prefix/subscriptions.json":
                    SubscriptionPosts++;
                    using (var body = await ReadRequestAsync(request, cancellationToken))
                    {
                        var subscription = body.RootElement.GetProperty("subscription");
                        Assert.AreEqual("remittance", subscription.GetProperty("payment_collection_method").GetString());
                        Assert.AreEqual("test-plan", subscription.GetProperty("product_handle").GetString());
                        _subscriptionReference = subscription.GetProperty("reference").GetString();
                    }

                    return new HttpResponseMessage(HttpStatusCode.Conflict);
                case "/prefix/subscriptions/lookup.json" when _subscriptionReference is not null:
                    Assert.AreEqual($"?reference={_subscriptionReference}", address.Query);
                    return Response(new
                    {
                        subscription = new
                        {
                            id = 73, state = "active", product = _product,
                            product_price_in_cents = 1234, next_assessment_at = "2027-02-01T00:00:00Z",
                            customer = new { id = 42, reference = _customerReference }
                        }
                    });
                case "/prefix/subscriptions/lookup.json":
                    return new HttpResponseMessage(HttpStatusCode.NotFound);
                default:
                    throw new InvalidOperationException($"Unexpected billing request to {address.AbsolutePath}.");
            }
        }

        private static async Task<JsonDocument> ReadRequestAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken));
            Assert.IsFalse(string.IsNullOrWhiteSpace(body.RootElement.GetProperty("uniqueness_token").GetString()));
            return body;
        }

        private static HttpResponseMessage Response(object body) => new(HttpStatusCode.OK) { Content = JsonContent.Create(body) };
    }
}
