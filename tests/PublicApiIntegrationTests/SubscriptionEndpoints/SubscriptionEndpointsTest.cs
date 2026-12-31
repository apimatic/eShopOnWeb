using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

/// <summary>Runs the real endpoints over an in-memory billing system, so no Maxio site is needed.</summary>
[TestClass]
public class SubscriptionEndpointsTest
{
    private WebApplicationFactory<Program> _application = null!;

    [TestInitialize]
    public void Initialize()
    {
        var billing = new FakeBillingGateway();
        _application = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            builder.ConfigureTestServices(services => services.AddSingleton<IBillingGateway>(billing)));
    }

    [TestCleanup]
    public void Cleanup() => _application.Dispose();

    [TestMethod]
    [DataRow("GET", "api/subscription-plans")]
    [DataRow("GET", "api/my-subscriptions")]
    [DataRow("POST", "api/subscriptions")]
    public async Task RequiresABearerToken(string method, string path)
    {
        var request = new HttpRequestMessage(new HttpMethod(method), path);
        if (method == "POST") request.Content = Json("""{"planHandle":"pro"}""");

        var response = await _application.CreateClient().SendAsync(request);

        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    public async Task SubscribesOnceAndShowsItInTheAccount()
    {
        var client = SignedInClient();

        var first = await client.PostAsync("api/subscriptions", Json("""{"planHandle":"pro"}"""));
        var second = await client.PostAsync("api/subscriptions", Json("""{"planHandle":"pro"}"""));
        var mine = await client.GetFromJsonAsync<JsonElement>("api/my-subscriptions");

        Assert.AreEqual(HttpStatusCode.Created, first.StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, second.StatusCode);
        var subscription = mine.GetProperty("subscriptions").EnumerateArray().Single();
        Assert.AreEqual("pro", subscription.GetProperty("planHandle").GetString());
        Assert.AreEqual(299m, subscription.GetProperty("price").GetDecimal());
        Assert.AreEqual("active", subscription.GetProperty("state").GetString());
        Assert.AreNotEqual(JsonValueKind.Null, subscription.GetProperty("nextBillingDate").ValueKind);
    }

    [TestMethod]
    [DataRow("""{"planHandle":"nope"}""", HttpStatusCode.NotFound)]
    [DataRow("""{}""", HttpStatusCode.BadRequest)]
    [DataRow("""{not json""", HttpStatusCode.BadRequest)]
    public async Task RejectsBadRequests(string body, HttpStatusCode expected)
    {
        var response = await SignedInClient().PostAsync("api/subscriptions", Json(body));

        Assert.AreEqual(expected, response.StatusCode);
    }

    private HttpClient SignedInClient()
    {
        var client = _application.CreateClient();
        client.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", ApiTokenHelper.GetNormalUserToken());
        return client;
    }

    private static StringContent Json(string body) => new(body, Encoding.UTF8, "application/json");

    private sealed class FakeBillingGateway : IBillingGateway
    {
        private readonly Dictionary<string, BillingCustomer> _customers = new();
        private readonly List<CustomerSubscription> _subscriptions = new();

        public Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<SubscriptionPlan>>(new[]
            {
                new SubscriptionPlan("pro", "Pro Plan", null, 29900, 1, "month", null, null, null, false)
            });

        public Task<BillingCustomer?> FindCustomerAsync(string reference, CancellationToken cancellationToken = default) =>
            Task.FromResult(_customers.GetValueOrDefault(reference));

        public Task<BillingCustomer> CreateCustomerAsync(NewBillingCustomer customer,
            CancellationToken cancellationToken = default)
        {
            var created = new BillingCustomer(_customers.Count + 1, customer.Reference);
            _customers.Add(customer.Reference, created);
            return Task.FromResult(created);
        }

        public Task<IReadOnlyList<CustomerSubscription>> ListSubscriptionsAsync(long customerId,
            CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<CustomerSubscription>>(_subscriptions.ToList());

        public Task<CustomerSubscription?> FindSubscriptionAsync(string reference,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(_subscriptions.SingleOrDefault(s => s.Reference == reference));

        public Task<CustomerSubscription> CreateSubscriptionAsync(NewSubscription subscription,
            CancellationToken cancellationToken = default)
        {
            var created = new CustomerSubscription(_subscriptions.Count + 1, subscription.Reference, "active",
                subscription.PlanHandle, "Pro Plan", 29900, "USD", 1, "month",
                DateTimeOffset.UtcNow.AddMonths(1), null, DateTimeOffset.UtcNow, false, "remittance");
            _subscriptions.Add(created);
            return Task.FromResult(created);
        }
    }
}
