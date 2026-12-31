using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.eShopWeb.ApplicationCore.Billing;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class SubscriptionEndpointsTest
{
    private static readonly FakeBillingService _billing = new();
    private static WebApplicationFactory<Program> _application = new();

    [ClassInitialize]
    public static void ClassInitialize(TestContext _) =>
        _application = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            builder.ConfigureTestServices(services => services.AddScoped<ISubscriptionBillingService>(_ => _billing)));

    [ClassCleanup]
    public static void ClassCleanup() => _application.Dispose();

    [TestInitialize]
    public void Reset() => _billing.Reset();

    private static HttpClient NewClient(bool authenticated = true)
    {
        var client = _application.CreateClient();
        if (authenticated)
        {
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", ApiTokenHelper.GetNormalUserToken());
        }

        return client;
    }

    private static Task<HttpResponseMessage> Subscribe(HttpClient client, string json) =>
        client.PostAsync("api/subscriptions", new StringContent(json, Encoding.UTF8, "application/json"));

    private static async Task<JsonElement> ReadJson(HttpResponseMessage response) =>
        JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;

    [TestMethod]
    public async Task AllEndpointsRequireAToken()
    {
        var client = NewClient(authenticated: false);

        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.GetAsync("api/subscription-plans")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.GetAsync("api/my-subscriptions")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await Subscribe(client, """{"planHandle":"pro"}""")).StatusCode);
    }

    [TestMethod]
    public async Task ListsPlans()
    {
        var response = await NewClient().GetAsync("api/subscription-plans");

        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        var plan = (await ReadJson(response)).GetProperty("subscriptionPlans")[0];
        Assert.AreEqual("pro", plan.GetProperty("handle").GetString());
        Assert.AreEqual(299m, plan.GetProperty("price").GetDecimal());
    }

    [TestMethod]
    public async Task SubscribesTheUserInTheToken()
    {
        var response = await Subscribe(NewClient(), """{"planHandle":"pro","userName":"someone-else@example.com"}""");

        Assert.AreEqual(HttpStatusCode.Created, response.StatusCode);
        var subscription = (await ReadJson(response)).GetProperty("subscription");
        Assert.AreEqual("active", subscription.GetProperty("state").GetString());
        Assert.AreEqual(FakeBillingService.NextBilling, subscription.GetProperty("nextBillingDate").GetDateTimeOffset());
        Assert.AreEqual("demouser@microsoft.com", _billing.LastUser!.UserName);
    }

    [TestMethod]
    public async Task ReturnsOkWhenAlreadySubscribed()
    {
        _billing.AlreadySubscribed = true;

        var response = await Subscribe(NewClient(), """{"planHandle":"pro"}""");

        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        Assert.IsTrue((await ReadJson(response)).GetProperty("alreadySubscribed").GetBoolean());
    }

    [TestMethod]
    public async Task ListsMySubscriptions()
    {
        var response = await NewClient().GetAsync("api/my-subscriptions");

        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        Assert.AreEqual(1, (await ReadJson(response)).GetProperty("subscriptions").GetArrayLength());
        Assert.AreEqual("demouser@microsoft.com", _billing.LastUser!.UserName);
    }

    [TestMethod]
    [DataRow("{}")]
    [DataRow("""{"planHandle":" "}""")]
    [DataRow("not json")]
    public async Task RejectsInvalidRequests(string json)
    {
        Assert.AreEqual(HttpStatusCode.BadRequest, (await Subscribe(NewClient(), json)).StatusCode);
        Assert.IsNull(_billing.LastUser);
    }

    [TestMethod]
    [DataRow(BillingError.PlanNotFound, HttpStatusCode.NotFound)]
    [DataRow(BillingError.Rejected, HttpStatusCode.UnprocessableEntity)]
    [DataRow(BillingError.InProgress, HttpStatusCode.Conflict)]
    [DataRow(BillingError.OutcomeUnknown, HttpStatusCode.ServiceUnavailable)]
    [DataRow(BillingError.Unavailable, HttpStatusCode.ServiceUnavailable)]
    [DataRow(BillingError.ProviderFailure, HttpStatusCode.BadGateway)]
    public async Task MapsBillingErrors(BillingError error, HttpStatusCode expected)
    {
        _billing.Failure = new BillingException(error, "safe message", new InvalidOperationException("internal detail"));

        var response = await Subscribe(NewClient(), """{"planHandle":"pro"}""");

        Assert.AreEqual(expected, response.StatusCode);
        var body = await response.Content.ReadAsStringAsync();
        StringAssert.Contains(body, "safe message");
        Assert.IsFalse(body.Contains("internal detail"));
    }

    private class FakeBillingService : ISubscriptionBillingService
    {
        public static readonly DateTimeOffset NextBilling = new(2027, 1, 31, 0, 0, 0, TimeSpan.Zero);

        private static readonly UserSubscription _subscription =
            new("1", "pro", "Pro", 299m, "USD", 1, "month", "active", NextBilling, null, false);

        public BillingUser? LastUser { get; private set; }
        public bool AlreadySubscribed { get; set; }
        public BillingException? Failure { get; set; }

        public void Reset() => (LastUser, AlreadySubscribed, Failure) = (null, false, null);

        public Task<SubscriptionPlanList> ListPlansAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(new SubscriptionPlanList(new[] { new SubscriptionPlan("pro", "Pro", null, 299m, "USD", 1, "month", false) }, false));

        public Task<SubscribeResult> SubscribeAsync(BillingUser user, string planHandle, CancellationToken cancellationToken = default)
        {
            LastUser = user;
            return Failure == null ? Task.FromResult(new SubscribeResult(_subscription, AlreadySubscribed)) : Task.FromException<SubscribeResult>(Failure);
        }

        public Task<IReadOnlyList<UserSubscription>> ListSubscriptionsAsync(BillingUser user, CancellationToken cancellationToken = default)
        {
            LastUser = user;
            return Task.FromResult<IReadOnlyList<UserSubscription>>(new[] { _subscription });
        }
    }
}
