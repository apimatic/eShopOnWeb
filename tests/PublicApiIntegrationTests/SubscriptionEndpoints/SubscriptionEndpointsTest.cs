using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.eShopWeb;
using Microsoft.eShopWeb.ApplicationCore.Billing;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class SubscriptionEndpointsTest
{
    private static readonly StubBillingService _billing = new();
    private static WebApplicationFactory<Program> _application = null!;

    [ClassInitialize]
    public static void Initialize(TestContext _) =>
        _application = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            builder.ConfigureTestServices(services => services.AddSingleton<ISubscriptionBillingService>(_billing)));

    [ClassCleanup]
    public static void Cleanup() => _application.Dispose();

    [TestInitialize]
    public void Reset() => _billing.Reset();

    [TestMethod]
    [DataRow("GET", "api/subscription-plans")]
    [DataRow("POST", "api/subscriptions")]
    [DataRow("GET", "api/my-subscriptions")]
    public async Task RequiresToken(string method, string path)
    {
        using var client = CreateClient();
        var request = new HttpRequestMessage(new HttpMethod(method), path);
        if (method == "POST")
        {
            request.Content = Json("""{"planHandle":"pro"}""");
        }

        var response = await client.SendAsync(request);

        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    public async Task ListsPlans()
    {
        var response = await CreateShopperClient().GetAsync("api/subscription-plans");

        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        var plan = (await response.Content.ReadAsStringAsync()).FromJson<ListSubscriptionPlansResponse>()!.SubscriptionPlans.Single();
        Assert.AreEqual("pro", plan.Handle);
        Assert.AreEqual(299m, plan.Price);
    }

    [TestMethod]
    public async Task SubscribesCallerOnceAndShowsItInTheirAccount()
    {
        var client = CreateShopperClient();

        var first = await client.PostAsync("api/subscriptions", Json("""{"planHandle":"pro"}"""));
        var second = await client.PostAsync("api/subscriptions", Json("""{"planHandle":"pro"}"""));
        var mine = await client.GetAsync("api/my-subscriptions");

        Assert.AreEqual(HttpStatusCode.Created, first.StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, second.StatusCode);
        var created = (await first.Content.ReadAsStringAsync()).FromJson<CreateSubscriptionResponse>()!;
        Assert.IsFalse(created.AlreadySubscribed);
        Assert.AreEqual("active", created.Subscription.State);
        Assert.IsNotNull(created.Subscription.NextBillingDate);
        Assert.IsTrue((await second.Content.ReadAsStringAsync()).FromJson<CreateSubscriptionResponse>()!.AlreadySubscribed);
        var listed = (await mine.Content.ReadAsStringAsync()).FromJson<ListMySubscriptionsResponse>()!.Subscriptions.Single();
        Assert.AreEqual(created.Subscription.Id, listed.Id);
        Assert.AreEqual(new Shopper("demouser@microsoft.com", "demouser@microsoft.com"), _billing.LastShopper);
    }

    [TestMethod]
    [DataRow("{}")]
    [DataRow("""{"planHandle":" "}""")]
    [DataRow("not json")]
    [DataRow("")]
    public async Task RejectsInvalidBody(string body)
    {
        var response = await CreateShopperClient().PostAsync("api/subscriptions", Json(body));

        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [TestMethod]
    [DataRow(BillingError.PlanNotFound, HttpStatusCode.NotFound)]
    [DataRow(BillingError.PaymentMethodRequired, HttpStatusCode.UnprocessableEntity)]
    [DataRow(BillingError.Rejected, HttpStatusCode.UnprocessableEntity)]
    [DataRow(BillingError.Unavailable, HttpStatusCode.ServiceUnavailable)]
    public async Task MapsBillingErrors(BillingError error, HttpStatusCode expected)
    {
        _billing.Failure = new BillingException(error, "reason");

        var response = await CreateShopperClient().PostAsync("api/subscriptions", Json("""{"planHandle":"pro"}"""));

        Assert.AreEqual(expected, response.StatusCode);
        StringAssert.Contains(await response.Content.ReadAsStringAsync(), "reason");
    }

    private static HttpClient CreateShopperClient()
    {
        var client = CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", ApiTokenHelper.GetNormalUserToken());
        return client;
    }

    // Over https, because a redirect from http would drop the Authorization header.
    private static HttpClient CreateClient() =>
        _application.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });

    private static StringContent Json(string body) => new(body, Encoding.UTF8, "application/json");

    private class StubBillingService : ISubscriptionBillingService
    {
        private static readonly ShopperSubscription _subscription = new(42, "pro", "Pro", 299m, "USD", 1, "month", "active",
            DateTimeOffset.UnixEpoch.AddYears(60), false, DateTimeOffset.UnixEpoch.AddYears(57));

        private bool _subscribed;

        public Shopper? LastShopper { get; private set; }
        public BillingException? Failure { get; set; }

        public void Reset()
        {
            _subscribed = false;
            LastShopper = null;
            Failure = null;
        }

        public Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<SubscriptionPlan>>(new[] { new SubscriptionPlan("pro", "Pro", null, 299m, "USD", 1, "month", false) });

        public Task<SubscribeResult> SubscribeAsync(Shopper shopper, string planHandle, CancellationToken cancellationToken = default)
        {
            if (Failure is not null)
            {
                throw Failure;
            }
            LastShopper = shopper;
            var result = new SubscribeResult(_subscription, Created: !_subscribed);
            _subscribed = true;
            return Task.FromResult(result);
        }

        public Task<IReadOnlyList<ShopperSubscription>> ListSubscriptionsAsync(Shopper shopper, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<ShopperSubscription>>(_subscribed ? new[] { _subscription } : Array.Empty<ShopperSubscription>());
    }
}
