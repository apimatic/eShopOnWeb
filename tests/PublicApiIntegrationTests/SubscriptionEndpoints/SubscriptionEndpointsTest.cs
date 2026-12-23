using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.eShopWeb;
using Microsoft.eShopWeb.ApplicationCore.Billing;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class SubscriptionEndpointsTest
{
    private static readonly StubSubscriptionService _service = new();
    private static WebApplicationFactory<Program> _application = null!;

    [ClassInitialize]
    public static void ClassInitialize(TestContext _)
    {
        _application = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            builder.ConfigureTestServices(services => services.AddSingleton<ISubscriptionService>(_service)));
    }

    [ClassCleanup(ClassCleanupBehavior.EndOfClass)]
    public static void ClassCleanup() => _application.Dispose();

    [TestInitialize]
    public void TestInitialize() => _service.Reset();

    private static HttpClient NewClient(bool authenticated = true)
    {
        // https, because following an HTTPS redirect would drop the Authorization header.
        var client = _application.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });
        if (authenticated)
        {
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", ApiTokenHelper.GetNormalUserToken());
        }

        return client;
    }

    private static StringContent Json(string body) => new(body, Encoding.UTF8, "application/json");

    [TestMethod]
    public async Task RequiresAuthentication()
    {
        var client = NewClient(authenticated: false);

        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.GetAsync("api/subscription-plans")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.GetAsync("api/my-subscriptions")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.PostAsync("api/subscriptions", Json("{\"planHandle\":\"gold\"}"))).StatusCode);
    }

    [TestMethod]
    public async Task ListsPlans()
    {
        var body = await NewClient().GetStringAsync("api/subscription-plans");
        var plan = body.FromJson<ListSubscriptionPlansResponse>()!.SubscriptionPlans[0];

        Assert.AreEqual("gold", plan.Handle);
        Assert.AreEqual(12.50m, plan.Price);
        Assert.AreEqual("USD", plan.Currency);
    }

    [TestMethod]
    public async Task ReturnsCreatedThenOkForTheUserInTheToken()
    {
        var client = NewClient();

        // An identity in the body must not be able to override the token.
        var first = await client.PostAsync("api/subscriptions", Json("{\"planHandle\":\"gold\",\"userName\":\"victim@example.com\"}"));
        _service.Created = false;
        var second = await client.PostAsync("api/subscriptions", Json("{\"planHandle\":\"gold\"}"));

        Assert.AreEqual(HttpStatusCode.Created, first.StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, second.StatusCode);
        Assert.AreEqual("demouser@microsoft.com", _service.LastUserName);

        var subscription = (await first.Content.ReadAsStringAsync()).FromJson<CreateSubscriptionResponse>()!.Subscription;
        Assert.AreEqual("active", subscription.State);
        Assert.AreEqual(12.50m, subscription.Price);
        Assert.AreEqual(StubSubscriptionService.NextBilling, subscription.NextBillingDate);
    }

    [TestMethod]
    public async Task ListsTheCallersSubscriptions()
    {
        var body = await NewClient().GetStringAsync("api/my-subscriptions");

        Assert.AreEqual(1, body.FromJson<ListMySubscriptionsResponse>()!.Subscriptions.Count);
        Assert.AreEqual("demouser@microsoft.com", _service.LastUserName);
    }

    [DataTestMethod]
    [DataRow("{}")]
    [DataRow("{\"planHandle\":\" \"}")]
    [DataRow("{not json")]
    public async Task RejectsInvalidRequests(string body)
    {
        var response = await NewClient().PostAsync("api/subscriptions", Json(body));

        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [TestMethod]
    public async Task MapsBillingFailuresToStatusCodes()
    {
        var expectations = new Dictionary<BillingException, HttpStatusCode>
        {
            [new SubscriptionPlanNotFoundException("gold")] = HttpStatusCode.NotFound,
            [new PaymentMethodRequiredException("gold")] = HttpStatusCode.UnprocessableEntity,
            [new BillingRejectedException()] = HttpStatusCode.UnprocessableEntity,
            [new BillingConfigurationException()] = HttpStatusCode.ServiceUnavailable,
            [new BillingUnavailableException(retryAfter: TimeSpan.FromSeconds(90))] = HttpStatusCode.ServiceUnavailable
        };

        foreach (var (failure, expected) in expectations)
        {
            _service.Failure = failure;
            var response = await NewClient().PostAsync("api/subscriptions", Json("{\"planHandle\":\"gold\"}"));

            Assert.AreEqual(expected, response.StatusCode, failure.GetType().Name);
            if (failure is BillingUnavailableException)
            {
                Assert.AreEqual(TimeSpan.FromSeconds(90), response.Headers.RetryAfter?.Delta);
            }
        }
    }

    private class StubSubscriptionService : ISubscriptionService
    {
        public static readonly DateTimeOffset NextBilling = new(2027, 1, 23, 0, 0, 0, TimeSpan.Zero);

        private static readonly CustomerSubscription _subscription =
            new(1, "ref", "gold", "Gold", 1250, "USD", 1, "month", "active", NextBilling, false, null);

        public bool Created { get; set; }
        public BillingException? Failure { get; set; }
        public string? LastUserName { get; private set; }

        public void Reset()
        {
            Created = true;
            Failure = null;
            LastUserName = null;
        }

        public Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<SubscriptionPlan>>(new[] { new SubscriptionPlan("gold", "Gold", null, 1250, "USD", 1, "month", false) });

        public Task<SubscribeResult> SubscribeAsync(string userName, string email, string planHandle, CancellationToken cancellationToken = default)
        {
            LastUserName = userName;
            return Failure is null
                ? Task.FromResult(new SubscribeResult(_subscription, Created))
                : Task.FromException<SubscribeResult>(Failure);
        }

        public Task<IReadOnlyList<CustomerSubscription>> ListSubscriptionsAsync(string userName, CancellationToken cancellationToken = default)
        {
            LastUserName = userName;
            return Task.FromResult<IReadOnlyList<CustomerSubscription>>(new[] { _subscription });
        }
    }
}
