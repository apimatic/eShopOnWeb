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
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

/// <summary>
/// The subscription endpoints over HTTP: authentication, identity from the token, routing and error
/// presentation. The billing service is replaced by an in-memory fake, so no request reaches Maxio.
/// </summary>
[TestClass]
public class SubscriptionEndpointsTest
{
    private static WebApplicationFactory<Program> _factory = null!;
    private static readonly FakeBilling Billing = new();

    [ClassInitialize]
    public static void Initialize(TestContext _)
    {
        _factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            builder.ConfigureTestServices(services => services.AddSingleton<ISubscriptionBillingService>(Billing)));
    }

    [ClassCleanup]
    public static void Cleanup() => _factory.Dispose();

    private static HttpClient Client(string? token = null)
    {
        var client = _factory.CreateClient();
        if (token is not null)
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    private static StringContent Json(object body) =>
        new(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");

    [DataTestMethod]
    [DataRow("GET", "api/subscription-plans")]
    [DataRow("GET", "api/my-subscriptions")]
    [DataRow("POST", "api/subscriptions")]
    [DataRow("POST", "api/subscriptions/1/switch")]
    [DataRow("POST", "api/subscriptions/1/cancel")]
    public async Task RequiresAToken(string method, string url)
    {
        var response = await Client().SendAsync(new HttpRequestMessage(new HttpMethod(method), url) { Content = Json(new { planHandle = "p" }) });

        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    public async Task ListsPlans()
    {
        var response = await Client(ApiTokenHelper.GetNormalUserToken()).GetAsync("api/subscription-plans");

        response.EnsureSuccessStatusCode();
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var plan = doc.RootElement.GetProperty("plans")[0];
        Assert.AreEqual("eshop-pro", plan.GetProperty("handle").GetString());
        Assert.AreEqual(299m, plan.GetProperty("price").GetDecimal());
        Assert.IsFalse(doc.RootElement.GetProperty("truncated").GetBoolean());
    }

    [TestMethod]
    public async Task SubscribesTheUserNamedByTheToken()
    {
        var response = await Client(ApiTokenHelper.GetNormalUserToken()).PostAsync("api/subscriptions", Json(new { planHandle = "eshop-pro" }));

        response.EnsureSuccessStatusCode();
        Assert.AreEqual("demouser@microsoft.com", Billing.LastSubscriber!.UserName);
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var subscription = doc.RootElement.GetProperty("subscription");
        Assert.AreEqual("eshop-pro", subscription.GetProperty("planHandle").GetString());
        Assert.AreEqual("active", subscription.GetProperty("state").GetString());
        Assert.IsTrue(subscription.TryGetProperty("nextBillingAt", out _));
    }

    [TestMethod]
    public async Task ListsTheCallersSubscriptions()
    {
        var response = await Client(ApiTokenHelper.GetNormalUserToken()).GetAsync("api/my-subscriptions");

        response.EnsureSuccessStatusCode();
        Assert.AreEqual("demouser@microsoft.com", Billing.LastSubscriber!.UserName);
    }

    [TestMethod]
    public async Task SwitchesWithTheRouteIdAndBodyHandle()
    {
        var response = await Client(ApiTokenHelper.GetNormalUserToken()).PostAsync("api/subscriptions/42/switch", Json(new { planHandle = "basic-plan" }));

        response.EnsureSuccessStatusCode();
        Assert.AreEqual((42, "basic-plan"), Billing.LastSwitch);
    }

    [TestMethod]
    public async Task CancelsWithTheRouteId()
    {
        var response = await Client(ApiTokenHelper.GetNormalUserToken()).PostAsync("api/subscriptions/43/cancel", null);

        response.EnsureSuccessStatusCode();
        Assert.AreEqual(43, Billing.LastCancel);
    }

    [DataTestMethod]
    [DataRow(BillingErrorKind.NotFound, HttpStatusCode.NotFound)]
    [DataRow(BillingErrorKind.InvalidRequest, HttpStatusCode.BadRequest)]
    [DataRow(BillingErrorKind.Conflict, HttpStatusCode.Conflict)]
    [DataRow(BillingErrorKind.Rejected, HttpStatusCode.UnprocessableEntity)]
    [DataRow(BillingErrorKind.Unavailable, HttpStatusCode.BadGateway)]
    [DataRow(BillingErrorKind.OutcomeUnknown, HttpStatusCode.ServiceUnavailable)]
    public async Task MapsBillingFailuresToProblemResponses(BillingErrorKind kind, HttpStatusCode expected)
    {
        Billing.NextFailure = new BillingException(kind, "caller-safe message", new[] { "detail one" });

        var response = await Client(ApiTokenHelper.GetNormalUserToken()).PostAsync("api/subscriptions/7/cancel", null);

        Assert.AreEqual(expected, response.StatusCode);
        Assert.AreEqual("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        var body = await response.Content.ReadAsStringAsync();
        StringAssert.Contains(body, "caller-safe message");
    }

    [TestMethod]
    public async Task RejectsATokenForAnUnknownUser()
    {
        var token = ApiTokenHelper.CreateToken("nobody@example.com", Array.Empty<string>());

        var response = await Client(token).GetAsync("api/my-subscriptions");

        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    private sealed class FakeBilling : ISubscriptionBillingService
    {
        private static readonly CustomerSubscription Active = new(1, "active", true, "eshop-pro", "Pro Plan", 29900, "USD",
            DateTimeOffset.UtcNow.AddMonths(1), null, DateTimeOffset.UtcNow);

        public Subscriber? LastSubscriber { get; private set; }
        public (int, string)? LastSwitch { get; private set; }
        public int? LastCancel { get; private set; }
        public BillingException? NextFailure { get; set; }

        public Task<SubscriptionPlanCatalog> GetPlansAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(new SubscriptionPlanCatalog(new[] { new SubscriptionPlan("eshop-pro", "Pro Plan", null, 29900, 1, "month") }, false));

        public Task<CustomerSubscription> SubscribeAsync(Subscriber subscriber, string planHandle, CancellationToken cancellationToken = default)
        {
            LastSubscriber = subscriber;
            return Task.FromResult(Active with { PlanHandle = planHandle });
        }

        public Task<IReadOnlyList<CustomerSubscription>> GetSubscriptionsAsync(Subscriber subscriber, CancellationToken cancellationToken = default)
        {
            LastSubscriber = subscriber;
            return Task.FromResult<IReadOnlyList<CustomerSubscription>>(new[] { Active });
        }

        public Task<CustomerSubscription> SwitchPlanAsync(Subscriber subscriber, int subscriptionId, string newPlanHandle, CancellationToken cancellationToken = default)
        {
            LastSwitch = (subscriptionId, newPlanHandle);
            return Task.FromResult(Active with { Id = subscriptionId, PlanHandle = newPlanHandle });
        }

        public Task<CustomerSubscription> CancelAsync(Subscriber subscriber, int subscriptionId, CancellationToken cancellationToken = default)
        {
            if (NextFailure is { } failure)
            {
                NextFailure = null;
                throw failure;
            }
            LastCancel = subscriptionId;
            return Task.FromResult(Active with { Id = subscriptionId, State = "canceled", IsActive = false, NextBillingAt = null });
        }
    }
}
