using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

/// <summary>
/// Exercises routing, authentication and serialization with the billing system replaced, so no
/// Maxio account is needed.
/// </summary>
[TestClass]
public class SubscriptionEndpointsTest
{
    [DataTestMethod]
    [DataRow("GET", "api/subscription-plans")]
    [DataRow("GET", "api/my-subscriptions")]
    [DataRow("POST", "api/subscriptions")]
    public async Task RequiresABearerToken(string method, string url)
    {
        using var request = new HttpRequestMessage(new HttpMethod(method), url);
        if (method == "POST") request.Content = Json("""{"planHandle":"gold"}""");

        var response = await ProgramTest.NewClient.SendAsync(request);

        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    public async Task SubscribesOnceAndShowsTheSubscription()
    {
        using var factory = CreateFactory(new StubBillingGateway());
        var client = CreateShopperClient(factory);

        var plans = await client.GetStringAsync("api/subscription-plans");
        var created = await client.PostAsync("api/subscriptions", Json("""{"planHandle":"gold"}"""));
        var repeated = await client.PostAsync("api/subscriptions", Json("""{"planHandle":"gold"}"""));
        var mine = await client.GetStringAsync("api/my-subscriptions");

        StringAssert.Contains(plans, "\"price\":15");
        Assert.AreEqual(HttpStatusCode.Created, created.StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, repeated.StatusCode);
        using var document = JsonDocument.Parse(mine);
        var subscription = document.RootElement.GetProperty("subscriptions").EnumerateArray().Single();
        Assert.AreEqual("gold", subscription.GetProperty("planHandle").GetString());
        Assert.AreEqual("active", subscription.GetProperty("state").GetString());
        Assert.AreEqual(15m, subscription.GetProperty("price").GetDecimal());
        Assert.AreNotEqual(JsonValueKind.Null, subscription.GetProperty("nextBillingDate").ValueKind);
    }

    [DataTestMethod]
    [DataRow("""{}""", HttpStatusCode.BadRequest)]
    [DataRow("""{"planHandle":"missing"}""", HttpStatusCode.NotFound)]
    public async Task RejectsBadPlanSelections(string body, HttpStatusCode expected)
    {
        using var factory = CreateFactory(new StubBillingGateway());

        var response = await CreateShopperClient(factory).PostAsync("api/subscriptions", Json(body));

        Assert.AreEqual(expected, response.StatusCode);
    }

    private static StringContent Json(string body) => new(body, Encoding.UTF8, "application/json");

    private static WebApplicationFactory<Program> CreateFactory(IBillingGateway gateway) =>
        new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            builder.ConfigureTestServices(services => services.AddSingleton(gateway)));

    private static HttpClient CreateShopperClient(WebApplicationFactory<Program> factory)
    {
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", ApiTokenHelper.GetNormalUserToken());
        return client;
    }

    private class StubBillingGateway : IBillingGateway
    {
        private readonly List<CustomerSubscription> _subscriptions = new();
        private BillingCustomer? _customer;

        public Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<SubscriptionPlan>>(
                new[] { new SubscriptionPlan("gold", "Gold", null, 1500, 1, "month", false) });

        public Task<BillingCustomer?> FindCustomerAsync(string reference, CancellationToken cancellationToken = default) =>
            Task.FromResult(_customer);

        public Task<BillingCustomer> CreateCustomerAsync(NewBillingCustomer customer, CancellationToken cancellationToken = default) =>
            Task.FromResult(_customer = new BillingCustomer(1, customer.Reference));

        public Task<IReadOnlyList<CustomerSubscription>> ListSubscriptionsAsync(long customerId,
            CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<CustomerSubscription>>(_subscriptions.ToList());

        public Task<CustomerSubscription> CreateSubscriptionAsync(long customerId, string planHandle, string uniquenessToken,
            CancellationToken cancellationToken = default)
        {
            var subscription = new CustomerSubscription(1, "active", planHandle, "Gold", 1500, "USD", 1, "month",
                DateTimeOffset.UtcNow.AddMonths(1), null, DateTimeOffset.UtcNow, false);
            _subscriptions.Add(subscription);
            return Task.FromResult(subscription);
        }
    }
}
