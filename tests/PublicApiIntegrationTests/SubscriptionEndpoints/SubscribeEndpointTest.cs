using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.eShopWeb.ApplicationCore.Constants;
using Microsoft.eShopWeb.PublicApi.AuthEndpoints;
using Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Http;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public sealed class SubscribeEndpointTest
{
    [TestMethod]
    public async Task ReturnsEnrollmentWhenAnotherRequestCreatedBothRecords()
    {
        using var maxio = new ConcurrentCreateHandler();
        using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["UseOnlyInMemoryDatabase"] = "true",
                ["Maxio:ApiKey"] = Guid.NewGuid().ToString("N"),
                ["Maxio:BaseUrl"] = "https://billing.example.invalid/proxy",
                ["Maxio:ProductFamilyHandle"] = "example-family"
            }));
            builder.ConfigureTestServices(services => services.Configure<HttpClientFactoryOptions>("MaxioClient", options =>
                options.HttpMessageHandlerBuilderActions.Add(handlerBuilder => handlerBuilder.PrimaryHandler = maxio)));
        });

        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });
        using var login = await client.PostAsJsonAsync("api/authenticate", new AuthenticateRequest
        {
            Username = "demouser@microsoft.com",
            Password = AuthorizationConstants.DEFAULT_PASSWORD
        });
        var authentication = await login.Content.ReadFromJsonAsync<AuthenticateResponse>();
        Assert.IsTrue(authentication?.Result);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", authentication!.Token);

        using var enrollment = await client.PostAsJsonAsync("api/subscriptions", new SubscribeRequest { PlanHandle = "example-plan" });
        Assert.AreEqual(HttpStatusCode.OK, enrollment.StatusCode);
        var subscription = await enrollment.Content.ReadFromJsonAsync<ShopperSubscription>();
        Assert.AreEqual(20L, subscription?.Id);
        Assert.AreEqual(2500L, subscription?.PriceInCents);
        Assert.AreEqual("EUR", subscription?.Currency);
        Assert.AreEqual("active", subscription?.State);
        Assert.AreEqual(1, maxio.CustomerCreates);
        Assert.AreEqual(1, maxio.SubscriptionCreates);
    }

    private sealed class ConcurrentCreateHandler : HttpMessageHandler
    {
        private string? _customerReference;
        private string? _subscriptionReference;

        public int CustomerCreates { get; private set; }
        public int SubscriptionCreates { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Assert.AreEqual("billing.example.invalid", request.RequestUri?.Host);
            Assert.AreEqual("Basic", request.Headers.Authorization?.Scheme);

            switch (request.RequestUri?.AbsolutePath)
            {
                case "/proxy/customers/lookup.json":
                    return _customerReference is null ? new(HttpStatusCode.NotFound) : Json(new
                    {
                        customer = new { id = 10, reference = _customerReference }
                    });
                case "/proxy/products/handle/example-plan.json":
                    return Json(new
                    {
                        product = new { handle = "example-plan", require_credit_card = false, product_family = new { handle = "example-family" } }
                    });
                case "/proxy/customers.json":
                    Assert.AreEqual(HttpMethod.Post, request.Method);
                    var customerJson = await request.Content!.ReadFromJsonAsync<JsonElement>(cancellationToken);
                    _customerReference = customerJson.GetProperty("customer").GetProperty("reference").GetString();
                    CustomerCreates++;
                    return new(HttpStatusCode.UnprocessableEntity);
                case "/proxy/subscriptions.json":
                    Assert.AreEqual(HttpMethod.Post, request.Method);
                    var subscriptionJson = await request.Content!.ReadFromJsonAsync<JsonElement>(cancellationToken);
                    var subscription = subscriptionJson.GetProperty("subscription");
                    Assert.AreEqual(10L, subscription.GetProperty("customer_id").GetInt64());
                    Assert.AreEqual("example-plan", subscription.GetProperty("product_handle").GetString());
                    Assert.AreEqual("remittance", subscription.GetProperty("payment_collection_method").GetString());
                    _subscriptionReference = subscription.GetProperty("reference").GetString();
                    SubscriptionCreates++;
                    return new(HttpStatusCode.UnprocessableEntity);
                case "/proxy/subscriptions/lookup.json":
                    Assert.IsNotNull(_subscriptionReference);
                    Assert.AreEqual($"?reference={Uri.EscapeDataString(_subscriptionReference)}", request.RequestUri.Query);
                    return Json(new
                    {
                        subscription = new
                        {
                            id = 20, reference = _subscriptionReference, customer = new { id = 10 },
                            product = new { handle = "example-plan", name = "Example Plan" },
                            product_price_in_cents = 2500, currency = "EUR", state = "active",
                            current_period_ends_at = DateTimeOffset.UtcNow.AddMonths(1)
                        }
                    });
                default:
                    throw new InvalidOperationException("Unexpected request to the Maxio API.");
            }
        }

        private static HttpResponseMessage Json<T>(T value) => new(HttpStatusCode.OK) { Content = JsonContent.Create(value) };
    }
}
