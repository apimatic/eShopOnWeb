using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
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
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class SubscriptionEndpointsTest
{
    private readonly FakeGateway _gateway = new();
    private WebApplicationFactory<Program> _application = null!;

    [TestInitialize]
    public void Initialize()
    {
        // The billing system is faked, so these tests never reach Maxio whatever is configured.
        _application = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            builder.ConfigureTestServices(services => services.AddSingleton<ISubscriptionBillingGateway>(_gateway)));
    }

    [TestCleanup]
    public void Cleanup() => _application.Dispose();

    private HttpClient Client(string? token)
    {
        // Start on https: an HTTPS redirect would drop the Authorization header.
        var client = _application.CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://localhost")
        });
        if (token is not null)
        {
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        }
        return client;
    }

    private static Task<HttpResponseMessage> Subscribe(HttpClient client, string? planHandle) =>
        client.PostAsJsonAsync("api/subscriptions", new { planHandle });

    private static async Task<JsonElement> Body(HttpResponseMessage response) =>
        JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;

    [DataTestMethod]
    [DataRow("GET", "api/subscription-plans")]
    [DataRow("GET", "api/my-subscriptions")]
    [DataRow("POST", "api/subscriptions")]
    public async Task RequiresAToken(string method, string url)
    {
        var response = await Client(null).SendAsync(new HttpRequestMessage(new HttpMethod(method), url)
        {
            Content = method == "POST" ? JsonContent.Create(new { planHandle = "pro" }) : null
        });

        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    public async Task ListsPlans()
    {
        var response = await Client(ApiTokenHelper.GetNormalUserToken()).GetAsync("api/subscription-plans");

        response.EnsureSuccessStatusCode();
        var plan = (await Body(response)).GetProperty("plans")[0];
        Assert.AreEqual("pro", plan.GetProperty("handle").GetString());
        Assert.AreEqual(299m, plan.GetProperty("price").GetDecimal());
    }

    [TestMethod]
    public async Task SubscribesTheTokenUserOnceAndShowsItInTheirAccount()
    {
        var client = Client(ApiTokenHelper.GetNormalUserToken());

        var first = await Subscribe(client, "pro");
        var second = await Subscribe(client, "pro");

        Assert.AreEqual(HttpStatusCode.Created, first.StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, second.StatusCode);
        Assert.IsTrue((await Body(second)).GetProperty("alreadySubscribed").GetBoolean());
        Assert.AreEqual("eshop:demouser@microsoft.com", _gateway.Customers.Single().Reference);

        var mine = (await Body(await client.GetAsync("api/my-subscriptions"))).GetProperty("subscriptions");
        Assert.AreEqual(1, mine.GetArrayLength());
        Assert.AreEqual("active", mine[0].GetProperty("state").GetString());
        Assert.AreEqual(29900, mine[0].GetProperty("priceInCents").GetInt32());
        Assert.AreNotEqual(JsonValueKind.Null, mine[0].GetProperty("nextBillingDate").ValueKind);
    }

    [TestMethod]
    public async Task DoesNotShowOneShoppersSubscriptionsToAnother()
    {
        await Subscribe(Client(ApiTokenHelper.GetNormalUserToken()), "pro");

        var response = await Client(ApiTokenHelper.GetAdminUserToken()).GetAsync("api/my-subscriptions");

        Assert.AreEqual(0, (await Body(response)).GetProperty("subscriptions").GetArrayLength());
    }

    [DataTestMethod]
    [DataRow(null, HttpStatusCode.BadRequest)]
    [DataRow(" ", HttpStatusCode.BadRequest)]
    [DataRow("unknown", HttpStatusCode.NotFound)]
    public async Task RejectsMissingOrUnknownPlan(string? planHandle, HttpStatusCode expected)
    {
        var response = await Subscribe(Client(ApiTokenHelper.GetNormalUserToken()), planHandle);

        Assert.AreEqual(expected, response.StatusCode);
    }

    [TestMethod]
    public async Task ReportsTheBillingSystemsRefusal()
    {
        _gateway.Failure = new BillingRejectedException(new[] { "No payment method was on file." });

        var response = await Subscribe(Client(ApiTokenHelper.GetNormalUserToken()), "pro");

        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        StringAssert.Contains(await response.Content.ReadAsStringAsync(), "No payment method was on file.");
    }

    [TestMethod]
    public async Task AsksTheClientToRetryWhenBillingIsUnavailable()
    {
        _gateway.Failure = new BillingUnavailableException("Busy.", TimeSpan.FromSeconds(30));

        var response = await Subscribe(Client(ApiTokenHelper.GetNormalUserToken()), "pro");

        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.AreEqual(TimeSpan.FromSeconds(30), response.Headers.RetryAfter!.Delta);
    }

    [TestMethod]
    public async Task DoesNotLeakConfigurationDetail()
    {
        _gateway.Failure = new BillingConfigurationException("Missing: Maxio:ApiKey.");

        var response = await Subscribe(Client(ApiTokenHelper.GetNormalUserToken()), "pro");

        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.IsFalse((await response.Content.ReadAsStringAsync()).Contains("Maxio:"));
    }

    private sealed class FakeGateway : ISubscriptionBillingGateway
    {
        private readonly List<(long CustomerId, CustomerSubscription Subscription)> _subscriptions = new();

        public List<BillingCustomer> Customers { get; } = new();

        public Exception? Failure { get; set; }

        public Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<SubscriptionPlan>>(new[]
            {
                new SubscriptionPlan("pro", "Pro", null, 29900, "USD", 1, "month", false, null, null, null)
            });

        public Task<BillingCustomer?> FindCustomerAsync(string reference, CancellationToken cancellationToken) =>
            Task.FromResult(Customers.SingleOrDefault(c => c.Reference == reference));

        public Task<BillingCustomer> CreateCustomerAsync(NewBillingCustomer customer, CancellationToken cancellationToken)
        {
            var created = new BillingCustomer(Customers.Count + 1, customer.Reference);
            Customers.Add(created);
            return Task.FromResult(created);
        }

        public Task<IReadOnlyList<CustomerSubscription>> ListSubscriptionsAsync(long customerId,
            CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<CustomerSubscription>>(
                _subscriptions.Where(s => s.CustomerId == customerId).Select(s => s.Subscription).ToList());

        public Task<CustomerSubscription> CreateSubscriptionAsync(NewSubscription subscription,
            CancellationToken cancellationToken)
        {
            if (Failure is not null) throw Failure;

            var created = new CustomerSubscription(_subscriptions.Count + 1, "active", subscription.Reference,
                subscription.PlanHandle, "Pro", 29900, "USD", 1, "month",
                DateTimeOffset.UtcNow.AddMonths(1), null, null, null, DateTimeOffset.UtcNow, false, "remittance");
            _subscriptions.Add((subscription.CustomerId, created));
            return Task.FromResult(created);
        }
    }
}
