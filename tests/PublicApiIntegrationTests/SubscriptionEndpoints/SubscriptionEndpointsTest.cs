using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class SubscriptionEndpointsTest
{
    [TestMethod]
    [DataRow("GET", "api/subscription-plans")]
    [DataRow("GET", "api/my-subscriptions")]
    [DataRow("POST", "api/subscriptions")]
    public async Task RequiresAToken(string method, string path)
    {
        using var application = CreateApplication(new StubGateway());

        var response = await application.CreateClient().SendAsync(new HttpRequestMessage(new HttpMethod(method), path));

        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    public async Task SubscribesTheTokenUserAndIsSafeToRepeat()
    {
        var gateway = new StubGateway();
        using var application = CreateApplication(gateway);
        var client = CreateShopperClient(application);

        var first = await client.PostAsync("api/subscriptions", Json("""{"planHandle":"eshop-pro"}"""));
        var second = await client.PostAsync("api/subscriptions", Json("""{"planHandle":"eshop-pro"}"""));
        var mine = await client.GetAsync("api/my-subscriptions");

        Assert.AreEqual(HttpStatusCode.Created, first.StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, second.StatusCode);
        Assert.AreEqual("eshop:demouser@microsoft.com", gateway.CustomerReference);

        using var body = JsonDocument.Parse(await mine.Content.ReadAsStringAsync());
        var subscription = body.RootElement.GetProperty("subscriptions")[0];
        Assert.AreEqual(1, body.RootElement.GetProperty("subscriptions").GetArrayLength());
        Assert.AreEqual("eshop-pro", subscription.GetProperty("planHandle").GetString());
        Assert.AreEqual(299m, subscription.GetProperty("price").GetDecimal());
        Assert.AreEqual("active", subscription.GetProperty("state").GetString());
        Assert.IsNotNull(subscription.GetProperty("nextBillingAt").GetString());
    }

    [TestMethod]
    [DataRow("""{"planHandle":"nope"}""", HttpStatusCode.NotFound)]
    [DataRow("""{"planHandle":" "}""", HttpStatusCode.BadRequest)]
    [DataRow("""{}""", HttpStatusCode.BadRequest)]
    [DataRow("not json", HttpStatusCode.BadRequest)]
    [DataRow("", HttpStatusCode.BadRequest)]
    public async Task RejectsBadRequests(string payload, HttpStatusCode expected)
    {
        using var application = CreateApplication(new StubGateway());

        var response = await CreateShopperClient(application).PostAsync("api/subscriptions", Json(payload));

        Assert.AreEqual(expected, response.StatusCode);
    }

    [TestMethod]
    public async Task ReportsABillingOutageAsServiceUnavailable()
    {
        using var application = CreateApplication(new StubGateway { Down = true });

        var response = await CreateShopperClient(application).GetAsync("api/subscription-plans");

        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.AreEqual(TimeSpan.FromSeconds(30), response.Headers.RetryAfter?.Delta);
    }

    private static StringContent Json(string payload) => new(payload, Encoding.UTF8, "application/json");

    private static WebApplicationFactory<Program> CreateApplication(IBillingGateway gateway) =>
        new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            builder.ConfigureTestServices(services => services.AddSingleton(gateway)));

    private static HttpClient CreateShopperClient(WebApplicationFactory<Program> application)
    {
        // https avoids a redirect, which would drop the Authorization header.
        var client = application.CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://localhost")
        });
        client.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", ApiTokenHelper.GetNormalUserToken());
        return client;
    }

    private class StubGateway : IBillingGateway
    {
        private readonly List<CustomerSubscription> _subscriptions = new();
        private BillingCustomer? _customer;

        public bool Down { get; set; }
        public string? CustomerReference => _customer?.Reference;

        public Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken) =>
            Down
                ? throw new BillingUnavailableException("down", retryAfter: TimeSpan.FromSeconds(30))
                : Task.FromResult<IReadOnlyList<SubscriptionPlan>>(new[]
                {
                    new SubscriptionPlan("eshop-pro", "Pro Plan", null, 29900, "USD", 1, "month", false)
                });

        public Task<BillingCustomer?> FindCustomerAsync(string reference, CancellationToken cancellationToken) =>
            Task.FromResult(_customer?.Reference == reference ? _customer : null);

        public Task<BillingCustomer> CreateCustomerAsync(NewBillingCustomer customer, CancellationToken cancellationToken) =>
            Task.FromResult(_customer = new BillingCustomer(1, customer.Reference));

        public Task<IReadOnlyList<CustomerSubscription>> ListSubscriptionsAsync(long customerId, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<CustomerSubscription>>(_subscriptions.ToArray());

        public Task<CustomerSubscription> CreateSubscriptionAsync(NewSubscription subscription, CancellationToken cancellationToken)
        {
            var created = new CustomerSubscription(1, subscription.Reference, "active", subscription.PlanHandle,
                "Pro Plan", 29900, "USD", 1, "month", DateTimeOffset.UtcNow.AddMonths(1), DateTimeOffset.UtcNow,
                false, "remittance");
            _subscriptions.Add(created);
            return Task.FromResult(created);
        }
    }
}
