using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.eShopWeb.ApplicationCore.Billing;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

/// <summary>
/// Runs the endpoints against an in-memory billing gateway, so that no request ever reaches Maxio.
/// </summary>
[TestClass]
public class SubscriptionEndpointsTest
{
    private readonly StubBillingGateway _gateway = new();
    private WebApplicationFactory<Program> _application = null!;

    [TestInitialize]
    public void Initialize()
    {
        _application = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            builder.ConfigureTestServices(services => services.AddSingleton<IBillingGateway>(_gateway)));
    }

    [TestCleanup]
    public void Cleanup() => _application.Dispose();

    [TestMethod]
    [DataRow("GET", "api/subscription-plans")]
    [DataRow("GET", "api/my-subscriptions")]
    [DataRow("POST", "api/subscriptions")]
    public async Task ReturnsUnauthorizedGivenNoToken(string method, string url)
    {
        var request = new HttpRequestMessage(new HttpMethod(method), url);
        if (method == "POST")
        {
            request.Content = JsonContent.Create(new { planHandle = "pro" });
        }

        var response = await _application.CreateClient().SendAsync(request);

        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    public async Task SubscribesAndListsSubscriptionForCallerOnly()
    {
        var client = CreateClient(ApiTokenHelper.GetNormalUserToken());

        var plans = await client.GetFromJsonAsync<ListSubscriptionPlansResponse>("api/subscription-plans");
        var plan = plans!.SubscriptionPlans.Single();
        Assert.AreEqual(299m, plan.Price);

        var first = await client.PostAsJsonAsync("api/subscriptions", new { planHandle = plan.Handle });
        Assert.AreEqual(HttpStatusCode.Created, first.StatusCode);
        var created = await first.Content.ReadFromJsonAsync<CreateSubscriptionResponse>();
        Assert.IsFalse(created!.AlreadySubscribed);
        Assert.AreEqual("Pro", created.Subscription!.PlanName);
        Assert.AreEqual("active", created.Subscription.State);
        Assert.AreEqual(299m, created.Subscription.Price);
        Assert.AreEqual(StubBillingGateway.NextBillingDate, created.Subscription.NextBillingDate);

        var second = await client.PostAsJsonAsync("api/subscriptions", new { planHandle = plan.Handle });
        Assert.AreEqual(HttpStatusCode.OK, second.StatusCode);
        var repeated = await second.Content.ReadFromJsonAsync<CreateSubscriptionResponse>();
        Assert.IsTrue(repeated!.AlreadySubscribed);
        Assert.AreEqual(created.Subscription.Id, repeated.Subscription!.Id);

        var mine = await client.GetFromJsonAsync<ListMySubscriptionsResponse>("api/my-subscriptions");
        Assert.AreEqual(created.Subscription.Id, mine!.Subscriptions.Single().Id);

        var others = await CreateClient(ApiTokenHelper.GetAdminUserToken())
            .GetFromJsonAsync<ListMySubscriptionsResponse>("api/my-subscriptions");
        Assert.AreEqual(0, others!.Subscriptions.Count);
    }

    [TestMethod]
    [DataRow("{}", HttpStatusCode.BadRequest)]
    [DataRow("{\"planHandle\":\" \"}", HttpStatusCode.BadRequest)]
    [DataRow("not json", HttpStatusCode.BadRequest)]
    [DataRow("{\"planHandle\":\"nope\"}", HttpStatusCode.NotFound)]
    public async Task ReturnsClientErrorGivenInvalidRequest(string body, HttpStatusCode expected)
    {
        var client = CreateClient(ApiTokenHelper.GetNormalUserToken());

        var response = await client.PostAsync("api/subscriptions", new StringContent(body, null, "application/json"));

        Assert.AreEqual(expected, response.StatusCode);
    }

    [TestMethod]
    public async Task MapsBillingFailuresToStatusCodes()
    {
        var client = CreateClient(ApiTokenHelper.GetNormalUserToken());

        _gateway.Failure = new BillingUnavailableException();
        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, (await client.GetAsync("api/subscription-plans")).StatusCode);

        _gateway.Failure = new BillingRequestRejectedException("Email: is invalid.");
        var response = await client.PostAsJsonAsync("api/subscriptions", new { planHandle = "pro" });
        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        StringAssert.Contains(await response.Content.ReadAsStringAsync(), "Email: is invalid.");
    }

    private HttpClient CreateClient(string token)
    {
        var client = _application.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    private class StubBillingGateway : IBillingGateway
    {
        public static readonly DateTimeOffset NextBillingDate = new(2030, 1, 1, 0, 0, 0, TimeSpan.Zero);

        private readonly Dictionary<string, BillingCustomer> _customers = new();
        private readonly List<(long CustomerId, Subscription Subscription)> _subscriptions = new();

        public Exception? Failure { get; set; }

        public Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken = default)
        {
            if (Failure is not null)
            {
                throw Failure;
            }

            return Task.FromResult<IReadOnlyList<SubscriptionPlan>>(new[]
            {
                new SubscriptionPlan { Handle = "pro", Name = "Pro", Price = 299m, Currency = "USD", Interval = 1, IntervalUnit = "month" }
            });
        }

        public Task<BillingCustomer?> FindCustomerAsync(string reference, CancellationToken cancellationToken = default) =>
            Task.FromResult(_customers.GetValueOrDefault(reference));

        public Task<BillingCustomer> CreateCustomerAsync(NewBillingCustomer customer, CancellationToken cancellationToken = default) =>
            Task.FromResult(_customers[customer.Reference] = new BillingCustomer(_customers.Count + 1));

        public Task<IReadOnlyList<Subscription>> ListSubscriptionsAsync(long customerId, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<Subscription>>(
                _subscriptions.Where(s => s.CustomerId == customerId).Select(s => s.Subscription).ToList());

        public Task<Subscription?> FindSubscriptionAsync(string reference, CancellationToken cancellationToken = default) =>
            Task.FromResult(_subscriptions.Select(s => s.Subscription).FirstOrDefault(s => s.Reference == reference));

        public Task<Subscription> CreateSubscriptionAsync(NewSubscription subscription, CancellationToken cancellationToken = default)
        {
            var created = new Subscription
            {
                Id = _subscriptions.Count + 100,
                Reference = subscription.Reference,
                State = "active",
                PlanHandle = subscription.PlanHandle,
                PlanName = "Pro",
                Price = 299m,
                Currency = "USD",
                NextAssessmentAt = NextBillingDate
            };
            _subscriptions.Add((subscription.CustomerId, created));
            return Task.FromResult(created);
        }
    }
}
