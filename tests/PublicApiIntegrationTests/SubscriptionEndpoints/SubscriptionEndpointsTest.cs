using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Hosting;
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
/// Exercises routing, authentication, identity and error mapping. The service is replaced, so that no test can
/// reach a real Maxio site even when the developer has credentials in user secrets.
/// </summary>
[TestClass]
public class SubscriptionEndpointsTest
{
    private static readonly StubSubscriptionService _service = new();
    private static WebApplicationFactory<Program> _application = new();

    [ClassInitialize]
    public static void ClassInitialize(TestContext _)
    {
        _application = _application.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
            services.AddSingleton<ISubscriptionService>(_service)));
    }

    [ClassCleanup]
    public static void ClassCleanup() => _application.Dispose();

    [TestInitialize]
    public void TestInitialize() => _service.Reset();

    private static HttpClient CreateClient(bool authenticated = true)
    {
        // An https address avoids a redirect, which would drop the token.
        var client = _application.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });
        if (authenticated)
        {
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", ApiTokenHelper.GetNormalUserToken());
        }
        return client;
    }

    [TestMethod]
    [DataRow("GET", "api/subscription-plans")]
    [DataRow("GET", "api/my-subscriptions")]
    [DataRow("POST", "api/subscriptions")]
    public async Task ReturnsUnauthorizedGivenNoToken(string method, string path)
    {
        var request = new HttpRequestMessage(new HttpMethod(method), path);
        if (method == "POST")
        {
            request.Content = JsonContent.Create(new { planHandle = "pro" });
        }

        var response = await CreateClient(authenticated: false).SendAsync(request);

        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.IsNull(_service.LastSubscriber);
    }

    [TestMethod]
    public async Task ReturnsPlans()
    {
        var model = await CreateClient().GetFromJsonAsync<ListSubscriptionPlansResponse>("api/subscription-plans");

        Assert.AreEqual(1, model!.SubscriptionPlans.Count);
        Assert.AreEqual("pro", model.SubscriptionPlans[0].Handle);
        Assert.AreEqual(299m, model.SubscriptionPlans[0].Price);
        Assert.AreEqual("USD", model.SubscriptionPlans[0].Currency);
    }

    [TestMethod]
    [DataRow(true, HttpStatusCode.Created)]
    [DataRow(false, HttpStatusCode.OK)]
    public async Task ReturnsSubscriptionOfTokenOwner(bool created, HttpStatusCode expectedStatus)
    {
        _service.Created = created;

        // An identity in the body must not have any effect.
        var response = await CreateClient().PostAsJsonAsync("api/subscriptions", new { planHandle = "pro", userName = "admin@microsoft.com" });
        var model = await response.Content.ReadFromJsonAsync<CreateSubscriptionResponse>();

        Assert.AreEqual(expectedStatus, response.StatusCode);
        Assert.AreEqual("demouser@microsoft.com", _service.LastSubscriber!.UserName);
        Assert.AreEqual("Pro", model!.Subscription.PlanName);
        Assert.AreEqual(299m, model.Subscription.Price);
        Assert.AreEqual("active", model.Subscription.State);
        Assert.AreEqual(StubSubscriptionService.NextBilling, model.Subscription.NextBillingAt);
    }

    [TestMethod]
    public async Task ReturnsMySubscriptions()
    {
        var model = await CreateClient().GetFromJsonAsync<ListMySubscriptionsResponse>("api/my-subscriptions");

        Assert.AreEqual(1, model!.Subscriptions.Count);
        Assert.AreEqual("demouser@microsoft.com", _service.LastSubscriber!.UserName);
    }

    [TestMethod]
    [DataRow("{}")]
    [DataRow("{\"planHandle\":\" \"}")]
    [DataRow("{oops")]
    public async Task ReturnsBadRequestGivenInvalidBody(string body)
    {
        var response = await CreateClient().PostAsync("api/subscriptions", new StringContent(body, null, "application/json"));

        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [TestMethod]
    public async Task MapsFailuresWithoutLeakingProviderDetails()
    {
        var cases = new Dictionary<Exception, HttpStatusCode>
        {
            [new PlanNotFoundException("x")] = HttpStatusCode.NotFound,
            [new PaymentMethodRequiredException("x")] = HttpStatusCode.UnprocessableEntity,
            [new BillingProviderException("internal detail", isUnavailable: true)] = HttpStatusCode.ServiceUnavailable,
            [new BillingProviderException("internal detail", isUnavailable: false)] = HttpStatusCode.BadGateway
        };

        foreach (var (exception, expectedStatus) in cases)
        {
            _service.Failure = exception;

            var response = await CreateClient().PostAsJsonAsync("api/subscriptions", new { planHandle = "x" });

            Assert.AreEqual(expectedStatus, response.StatusCode);
            Assert.IsFalse((await response.Content.ReadAsStringAsync()).Contains("internal detail"));
        }
    }

    private class StubSubscriptionService : ISubscriptionService
    {
        public static readonly DateTimeOffset NextBilling = new(2027, 1, 31, 12, 0, 0, TimeSpan.Zero);

        private static readonly BillingSubscription _subscription = new(1, "active")
        {
            PlanHandle = "pro",
            PlanName = "Pro",
            Price = 299m,
            Currency = "USD",
            NextAssessmentAt = NextBilling
        };

        public bool Created { get; set; }
        public Exception? Failure { get; set; }
        public Subscriber? LastSubscriber { get; private set; }

        public void Reset() => (Created, Failure, LastSubscriber) = (true, null, null);

        public Task<IReadOnlyList<BillingPlan>> ListPlansAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<BillingPlan>>(new[] { new BillingPlan("pro", "Pro", null, 299m, "USD", 1, "month") });

        public Task<SubscribeResult> SubscribeAsync(Subscriber subscriber, string planHandle, CancellationToken cancellationToken = default)
        {
            LastSubscriber = subscriber;
            return Failure is null ? Task.FromResult(new SubscribeResult(_subscription, Created)) : Task.FromException<SubscribeResult>(Failure);
        }

        public Task<IReadOnlyList<BillingSubscription>> ListSubscriptionsAsync(Subscriber subscriber, CancellationToken cancellationToken = default)
        {
            LastSubscriber = subscriber;
            return Task.FromResult<IReadOnlyList<BillingSubscription>>(new[] { _subscription });
        }
    }
}
