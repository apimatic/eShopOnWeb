using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.eShopWeb;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;
using Microsoft.eShopWeb.Infrastructure.Billing;
using Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Threading;
using System.Threading.Tasks;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

/// <summary>
/// Runs the endpoints against a billing system kept in memory; these tests never reach Maxio.
/// </summary>
[TestClass]
public class SubscriptionEndpointsTest
{
    private static WebApplicationFactory<Program> _application = new();
    private static InMemoryBillingGateway _gateway = new();

    [ClassInitialize]
    public static void ClassInitialize(TestContext _)
    {
        _application = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            builder.ConfigureTestServices(services => services.AddScoped<IBillingGateway>(_ => _gateway)));
    }

    [ClassCleanup]
    public static void ClassCleanup() => _application.Dispose();

    [TestInitialize]
    public void TestInitialize() => _gateway = new InMemoryBillingGateway();

    [DataTestMethod]
    [DataRow("GET", "api/subscription-plans")]
    [DataRow("GET", "api/my-subscriptions")]
    [DataRow("POST", "api/subscriptions")]
    public async Task ReturnsUnauthorizedWithoutToken(string method, string path)
    {
        var request = new HttpRequestMessage(new HttpMethod(method), path);
        if (method == "POST") request.Content = JsonContent.Create(new { planHandle = "pro" });

        var response = await _application.CreateClient().SendAsync(request);

        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    public async Task ReturnsPlans()
    {
        var response = await NewClient().GetAsync("api/subscription-plans");
        response.EnsureSuccessStatusCode();
        var model = (await response.Content.ReadAsStringAsync()).FromJson<ListSubscriptionPlansResponse>();

        var plan = model!.SubscriptionPlans.Single();
        Assert.AreEqual("pro", plan.Handle);
        Assert.AreEqual(299m, plan.Price);
    }

    [TestMethod]
    public async Task SubscribesOnceAndListsSubscription()
    {
        var client = NewClient();

        var responses = await Task.WhenAll(Subscribe(client, "pro"), Subscribe(client, "pro"));
        var subscriptions = (await client.GetStringAsync("api/my-subscriptions")).FromJson<ListMySubscriptionsResponse>()!.Subscriptions;

        CollectionAssert.AreEquivalent(new[] { HttpStatusCode.Created, HttpStatusCode.OK }, responses.Select(r => r.StatusCode).ToArray());
        var created = (await responses[0].Content.ReadAsStringAsync()).FromJson<CreateSubscriptionResponse>()!.Subscription;
        Assert.AreEqual("active", created.State);
        Assert.AreEqual(299m, created.Price);
        Assert.IsNotNull(created.NextBillingDate);
        Assert.AreEqual(created.Id, subscriptions.Single().Id);
    }

    [TestMethod]
    public async Task DoesNotListSubscriptionsOfAnotherUser()
    {
        await Subscribe(NewClient(), "pro");

        var body = await NewClient(ApiTokenHelper.GetAdminUserToken()).GetStringAsync("api/my-subscriptions");

        Assert.AreEqual(0, body.FromJson<ListMySubscriptionsResponse>()!.Subscriptions.Count);
    }

    [DataTestMethod]
    [DataRow("{}", HttpStatusCode.BadRequest)]
    [DataRow("{\"planHandle\":\" \"}", HttpStatusCode.BadRequest)]
    [DataRow("not json", HttpStatusCode.BadRequest)]
    [DataRow("{\"planHandle\":\"nope\"}", HttpStatusCode.NotFound)]
    public async Task RejectsInvalidRequest(string body, HttpStatusCode expected)
    {
        var content = new StringContent(body, new MediaTypeHeaderValue("application/json"));

        var response = await NewClient().PostAsync("api/subscriptions", content);

        Assert.AreEqual(expected, response.StatusCode);
    }

    [TestMethod]
    public async Task ReturnsServiceUnavailableWhenBillingIsDown()
    {
        _gateway.Failure = new BillingUnavailableException();

        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, (await Subscribe(NewClient(), "pro")).StatusCode);
    }

    [TestMethod]
    public async Task ReturnsServiceUnavailableForBillingOnlyWhenNotConfigured()
    {
        using var application = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            builder.ConfigureTestServices(services => services.PostConfigure<MaxioOptions>(o => o.ApiKey = null)));
        var client = application.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", ApiTokenHelper.GetNormalUserToken());

        var billing = await client.GetAsync("api/subscription-plans");
        var catalog = await client.GetAsync("api/catalog-brands");

        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, billing.StatusCode);
        Assert.IsFalse((await billing.Content.ReadAsStringAsync()).Contains("ApiKey"));
        Assert.AreEqual(HttpStatusCode.OK, catalog.StatusCode);
    }

    private static HttpClient NewClient(string? token = null)
    {
        var client = _application.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token ?? ApiTokenHelper.GetNormalUserToken());
        return client;
    }

    private static Task<HttpResponseMessage> Subscribe(HttpClient client, string planHandle)
        => client.PostAsJsonAsync("api/subscriptions", new CreateSubscriptionRequest { PlanHandle = planHandle });

    private class InMemoryBillingGateway : IBillingGateway
    {
        private readonly Dictionary<string, long> _customers = new();
        private readonly List<(long CustomerId, CustomerSubscription Subscription)> _subscriptions = new();

        public Exception? Failure { get; set; }

        public Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken = default)
            => Failure is not null
                ? throw Failure
                : Task.FromResult<IReadOnlyList<SubscriptionPlan>>(new[]
                {
                    new SubscriptionPlan("pro", "Pro Plan", null, 299m, "USD", 1, "month", false, null, null, null, null)
                });

        public Task<long?> FindCustomerIdAsync(string customerReference, CancellationToken cancellationToken = default)
            => Task.FromResult(_customers.TryGetValue(customerReference, out var id) ? id : (long?)null);

        public Task<long> CreateCustomerAsync(Subscriber subscriber, CancellationToken cancellationToken = default)
        {
            _customers.Add(subscriber.BillingReference, _customers.Count + 1);
            return Task.FromResult((long)_customers.Count);
        }

        public Task<IReadOnlyList<CustomerSubscription>> ListSubscriptionsAsync(long customerId, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<CustomerSubscription>>(
                _subscriptions.Where(s => s.CustomerId == customerId).Select(s => s.Subscription).ToList());

        public async Task<CustomerSubscription> CreateSubscriptionAsync(long customerId, string planHandle, string subscriptionReference,
            CancellationToken cancellationToken = default)
        {
            await Task.Delay(100, cancellationToken); // leave room for a double-click to overlap
            var subscription = new CustomerSubscription(_subscriptions.Count + 1, planHandle, "Pro Plan", 299m, "USD", 1, "month", "active",
                DateTimeOffset.UtcNow.AddMonths(1), null, false, DateTimeOffset.UtcNow, null);
            _subscriptions.Add((customerId, subscription));
            return subscription;
        }
    }
}
