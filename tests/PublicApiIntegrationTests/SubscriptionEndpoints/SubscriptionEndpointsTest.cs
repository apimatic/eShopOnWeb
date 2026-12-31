using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;
using Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class SubscriptionEndpointsTest
{
    private static WebApplicationFactory<Program> _application = new();
    private static readonly StubSubscriptionService _service = new();

    [ClassInitialize]
    public static void ClassInitialize(TestContext _)
    {
        _application = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            builder.ConfigureTestServices(services => services.AddScoped<ISubscriptionService>(_ => _service)));
    }

    [ClassCleanup]
    public static void ClassCleanup() => _application.Dispose();

    [DataTestMethod]
    [DataRow("GET", "api/subscription-plans")]
    [DataRow("POST", "api/subscriptions")]
    [DataRow("GET", "api/my-subscriptions")]
    public async Task ReturnsUnauthorizedWithoutToken(string method, string path)
    {
        var request = new HttpRequestMessage(new HttpMethod(method), path);
        if (method == "POST")
        {
            request.Content = JsonContent.Create(new { planHandle = "pro" });
        }

        var response = await _application.CreateClient().SendAsync(request);

        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    public async Task ListsPlans()
    {
        var response = await NewAuthenticatedClient().GetFromJsonAsync<ListSubscriptionPlansResponse>("api/subscription-plans");

        var plan = response!.SubscriptionPlans.Single();
        Assert.AreEqual("pro", plan.Handle);
        Assert.AreEqual(299m, plan.Price);
        Assert.AreEqual("month", plan.BillingIntervalUnit);
    }

    [TestMethod]
    public async Task SubscribesCallerIdentifiedByToken()
    {
        var response = await NewAuthenticatedClient().PostAsJsonAsync("api/subscriptions", new { planHandle = "pro", userName = "someone@else.com" });

        Assert.AreEqual(HttpStatusCode.Created, response.StatusCode);
        var model = await response.Content.ReadFromJsonAsync<CreateSubscriptionResponse>();
        Assert.IsFalse(model!.AlreadySubscribed);
        Assert.AreEqual("demouser@microsoft.com", model.Subscription.PlanName); // echoed by the stub
        Assert.AreEqual("active", model.Subscription.State);
        Assert.AreEqual(StubSubscriptionService.NextBillingDate, model.Subscription.NextBillingDate);
    }

    [DataTestMethod]
    [DataRow("""{"planHandle":"existing"}""", HttpStatusCode.OK)]
    [DataRow("""{"planHandle":"unknown"}""", HttpStatusCode.NotFound)]
    [DataRow("""{"planHandle":"rejected"}""", HttpStatusCode.UnprocessableEntity)]
    [DataRow("""{"planHandle":"unavailable"}""", HttpStatusCode.ServiceUnavailable)]
    [DataRow("""{"planHandle":" "}""", HttpStatusCode.BadRequest)]
    [DataRow("{}", HttpStatusCode.BadRequest)]
    [DataRow("{malformed", HttpStatusCode.BadRequest)]
    public async Task SubscribeReturnsStatusCode(string body, HttpStatusCode expected)
    {
        var response = await NewAuthenticatedClient().PostAsync("api/subscriptions", new StringContent(body, Encoding.UTF8, "application/json"));

        Assert.AreEqual(expected, response.StatusCode);
    }

    [TestMethod]
    public async Task ListsCallersSubscriptions()
    {
        var response = await NewAuthenticatedClient().GetFromJsonAsync<ListMySubscriptionsResponse>("api/my-subscriptions");

        Assert.AreEqual("demouser@microsoft.com", response!.Subscriptions.Single().PlanName); // echoed by the stub
    }

    private static HttpClient NewAuthenticatedClient()
    {
        var client = _application.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", ApiTokenHelper.GetNormalUserToken());
        return client;
    }

    private class StubSubscriptionService : ISubscriptionService
    {
        public static readonly DateTimeOffset NextBillingDate = new(2027, 1, 31, 0, 0, 0, TimeSpan.Zero);

        public Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<SubscriptionPlan>>(new[] { new SubscriptionPlan("pro", "Pro", null, 299m, 1, "month", false) });

        public Task<SubscribeResult> SubscribeAsync(string userName, string planHandle, CancellationToken cancellationToken = default) => planHandle switch
        {
            "unknown" => throw new SubscriptionPlanNotFoundException(planHandle),
            "rejected" => throw new BillingRequestRejectedException("Rejected"),
            "unavailable" => throw new BillingUnavailableException("Unavailable"),
            _ => Task.FromResult(new SubscribeResult(SubscriptionOf(userName), AlreadySubscribed: planHandle == "existing"))
        };

        public Task<IReadOnlyList<CustomerSubscription>> ListSubscriptionsAsync(string userName, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<CustomerSubscription>>(new[] { SubscriptionOf(userName) });

        private static CustomerSubscription SubscriptionOf(string userName)
            => new() { Id = 1, PlanHandle = "pro", PlanName = userName, State = "active", NextBillingDate = NextBillingDate };
    }
}
