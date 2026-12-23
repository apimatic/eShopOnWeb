using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.eShopWeb;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;
using Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using System;
using System.Collections.Generic;
using System.Linq;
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
    private StubBillingGateway _billing = null!;
    private WebApplicationFactory<Program> _application = null!;

    [TestInitialize]
    public void Initialize()
    {
        _billing = new StubBillingGateway();
        // The billing system is replaced so these tests never leave the machine.
        _application = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            builder.ConfigureTestServices(services => services.AddSingleton<IBillingGateway>(_billing)));
    }

    [TestCleanup]
    public void Cleanup() => _application.Dispose();

    // https from the start: if the host has an HTTPS port configured, following its redirect
    // from http would drop the Authorization header.
    private HttpClient NewClient() =>
        _application.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });

    private HttpClient SignedInClient()
    {
        var client = NewClient();
        client.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", ApiTokenHelper.GetNormalUserToken());
        return client;
    }

    private static StringContent Json(string json) => new(json, Encoding.UTF8, "application/json");

    [TestMethod]
    [DataRow("GET", "api/subscription-plans")]
    [DataRow("GET", "api/my-subscriptions")]
    [DataRow("POST", "api/subscriptions")]
    public async Task RequiresAToken(string method, string url)
    {
        var request = new HttpRequestMessage(new HttpMethod(method), url);
        if (method == "POST") request.Content = Json("""{"planHandle":"pro"}""");

        var response = await NewClient().SendAsync(request);

        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    public async Task ListsPlans()
    {
        var response = await SignedInClient().GetAsync("api/subscription-plans");
        response.EnsureSuccessStatusCode();
        var model = (await response.Content.ReadAsStringAsync()).FromJson<ListSubscriptionPlansResponse>();

        Assert.AreEqual("pro", model!.Plans.Single().Handle);
        Assert.AreEqual(299m, model.Plans.Single().Price);
    }

    [TestMethod]
    public async Task SubscribesOnceAndShowsItInTheAccount()
    {
        var client = SignedInClient();

        var first = await client.PostAsync("api/subscriptions", Json("""{"planHandle":"pro"}"""));
        var second = await client.PostAsync("api/subscriptions", Json("""{"planHandle":"pro"}"""));
        var mine = await client.GetAsync("api/my-subscriptions");

        Assert.AreEqual(HttpStatusCode.Created, first.StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, second.StatusCode);
        var subscription = (await mine.Content.ReadAsStringAsync()).FromJson<ListMySubscriptionsResponse>()!.Subscriptions.Single();
        Assert.AreEqual("pro", subscription.PlanHandle);
        Assert.AreEqual("active", subscription.State);
        Assert.IsNotNull(subscription.NextBillingAt);
        // The identity comes from the token.
        Assert.AreEqual("demouser@microsoft.com", _billing.CustomerReference);
    }

    [TestMethod]
    [DataRow("{}", HttpStatusCode.BadRequest)]
    [DataRow("not json", HttpStatusCode.BadRequest)]
    [DataRow("""{"planHandle":"nope"}""", HttpStatusCode.NotFound)]
    public async Task RejectsBadRequests(string body, HttpStatusCode expected)
    {
        var response = await SignedInClient().PostAsync("api/subscriptions", Json(body));

        Assert.AreEqual(expected, response.StatusCode);
    }

    [TestMethod]
    [DataRow("rejected", HttpStatusCode.UnprocessableEntity)]
    [DataRow("unconfigured", HttpStatusCode.ServiceUnavailable)]
    [DataRow("unreachable", HttpStatusCode.BadGateway)]
    [DataRow("throttled", HttpStatusCode.ServiceUnavailable)]
    public async Task MapsBillingFailuresToStatusCodes(string failure, HttpStatusCode expected)
    {
        _billing.Failure = failure switch
        {
            "rejected" => new BillingRejectedException(new[] { "No." }),
            "unconfigured" => new BillingNotConfiguredException("Subscription billing is not configured."),
            "unreachable" => new BillingUnavailableException("The billing system could not be reached."),
            _ => new BillingUnavailableException("Slow down.", TimeSpan.FromMinutes(1))
        };

        var response = await SignedInClient().GetAsync("api/subscription-plans");

        Assert.AreEqual(expected, response.StatusCode);
    }

    private class StubBillingGateway : IBillingGateway
    {
        private readonly List<CustomerSubscription> _subscriptions = new();
        private BillingCustomer? _customer;

        public Exception? Failure { get; set; }
        public string? CustomerReference => _customer?.Reference;

        public Task<IReadOnlyList<SubscriptionPlan>> ListPlansAsync(CancellationToken cancellationToken = default) =>
            Failure is not null
                ? Task.FromException<IReadOnlyList<SubscriptionPlan>>(Failure)
                : Task.FromResult<IReadOnlyList<SubscriptionPlan>>(new[]
                {
                    new SubscriptionPlan("pro", "Pro Plan", null, 29900, 1, "month", null, null, null, false)
                });

        public Task<BillingCustomer?> FindCustomerByReferenceAsync(string reference, CancellationToken cancellationToken = default) =>
            Task.FromResult(_customer);

        public Task<BillingCustomer> CreateCustomerAsync(Subscriber subscriber, CancellationToken cancellationToken = default) =>
            Task.FromResult(_customer = new BillingCustomer(1, subscriber.Reference));

        public Task<IReadOnlyList<CustomerSubscription>> ListSubscriptionsAsync(long customerId, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<CustomerSubscription>>(_subscriptions.ToList());

        public Task<CustomerSubscription> CreateSubscriptionAsync(long customerId, string planHandle, string reference,
            CancellationToken cancellationToken = default)
        {
            var subscription = new CustomerSubscription(10, "active", planHandle, "Pro Plan", 29900, "USD", 1, "month",
                DateTimeOffset.UtcNow.AddMonths(1), null, false, DateTimeOffset.UtcNow);
            _subscriptions.Add(subscription);
            return Task.FromResult(subscription);
        }
    }
}
