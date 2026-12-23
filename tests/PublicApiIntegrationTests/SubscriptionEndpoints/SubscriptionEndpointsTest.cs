using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class SubscriptionEndpointsTest
{
    private const string Reference = "eshop:demouser@microsoft.com";

    // The billing system is always replaced: these tests must never reach a real one.
    private readonly ISubscriptionBillingGateway _billing = Substitute.For<ISubscriptionBillingGateway>();
    private readonly List<CustomerSubscription> _subscriptions = new();
    private WebApplicationFactory<Program> _application = null!;

    [TestInitialize]
    public void Initialize()
    {
        _billing.ListPlansAsync(Arg.Any<CancellationToken>()).Returns(new List<SubscriptionPlan>
        {
            new("pro", "Pro", null, 29900, 1, "month", "family", false),
            new("basic", "Basic", null, 2900, 1, "month", "family", false)
        });
        _billing.FindCustomerByReferenceAsync(Reference, Arg.Any<CancellationToken>()).Returns(new BillingCustomer(1, Reference));
        _billing.ListSubscriptionsAsync(1, Arg.Any<CancellationToken>()).Returns(_ => _subscriptions.ToArray());
        _billing.CreateSubscriptionAsync(Arg.Any<NewSubscription>(), Arg.Any<CancellationToken>()).Returns(call =>
        {
            var created = new CustomerSubscription(10, call.Arg<NewSubscription>().Reference, "active", "pro", "Pro", "family",
                29900, "USD", 1, "month", new DateTimeOffset(2027, 1, 1, 0, 0, 0, TimeSpan.Zero), null, DateTimeOffset.UtcNow, false);
            _subscriptions.Add(created);
            return created;
        });

        _application = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            builder.ConfigureTestServices(services =>
            {
                services.RemoveAll<ISubscriptionBillingGateway>();
                services.AddSingleton(_billing);
            }));
    }

    [TestCleanup]
    public void Cleanup() => _application.Dispose();

    [DataTestMethod]
    [DataRow("GET", "api/subscription-plans")]
    [DataRow("GET", "api/my-subscriptions")]
    [DataRow("POST", "api/subscriptions")]
    public async Task RequiresAToken(string method, string path)
    {
        var request = new HttpRequestMessage(new HttpMethod(method), path);
        if (method == "POST") request.Content = Json("""{"planHandle":"pro"}""");

        var response = await _application.CreateClient().SendAsync(request);

        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    public async Task ListsPlansCheapestFirst()
    {
        var response = await SignedInClient().GetAsync("api/subscription-plans");

        var plans = (await ReadAsync(response)).GetProperty("subscriptionPlans");
        Assert.AreEqual("basic", plans[0].GetProperty("handle").GetString());
        Assert.AreEqual(29m, plans[0].GetProperty("price").GetDecimal());
    }

    [TestMethod]
    public async Task SubscribesOnceAndShowsItInTheAccount()
    {
        var client = SignedInClient();

        var first = await client.PostAsync("api/subscriptions", Json("""{"planHandle":"pro"}"""));
        var second = await client.PostAsync("api/subscriptions", Json("""{"planHandle":"pro"}"""));
        var mine = await ReadAsync(await client.GetAsync("api/my-subscriptions"));

        Assert.AreEqual(HttpStatusCode.Created, first.StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, second.StatusCode);
        Assert.IsTrue((await ReadAsync(second)).GetProperty("alreadySubscribed").GetBoolean());

        var subscription = mine.GetProperty("subscriptions")[0];
        Assert.AreEqual(1, mine.GetProperty("subscriptions").GetArrayLength());
        Assert.AreEqual("pro", subscription.GetProperty("planHandle").GetString());
        Assert.AreEqual(299m, subscription.GetProperty("price").GetDecimal());
        Assert.AreEqual("active", subscription.GetProperty("state").GetString());
        Assert.AreEqual("2027-01-01T00:00:00+00:00", subscription.GetProperty("nextBillingAt").GetString());
    }

    [DataTestMethod]
    [DataRow("""{}""", HttpStatusCode.BadRequest)]
    [DataRow("""{"planHandle":"nope"}""", HttpStatusCode.NotFound)]
    public async Task RejectsBadRequests(string body, HttpStatusCode expected)
    {
        var response = await SignedInClient().PostAsync("api/subscriptions", Json(body));

        Assert.AreEqual(expected, response.StatusCode);
    }

    [TestMethod]
    public async Task RefusesASecondPlan()
    {
        var client = SignedInClient();
        await client.PostAsync("api/subscriptions", Json("""{"planHandle":"pro"}"""));

        var response = await client.PostAsync("api/subscriptions", Json("""{"planHandle":"basic"}"""));

        Assert.AreEqual(HttpStatusCode.Conflict, response.StatusCode);
    }

    [TestMethod]
    public async Task PassesOnBillingRejections()
    {
        _billing.CreateSubscriptionAsync(Arg.Any<NewSubscription>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new BillingRejectedException(new[] { "Declined." }));

        var response = await SignedInClient().PostAsync("api/subscriptions", Json("""{"planHandle":"pro"}"""));

        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        StringAssert.Contains(await response.Content.ReadAsStringAsync(), "Declined.");
    }

    [TestMethod]
    public async Task HidesConfigurationDetails()
    {
        _billing.ListPlansAsync(Arg.Any<CancellationToken>())
            .ThrowsAsync(new BillingNotConfiguredException("Maxio:ApiKey is missing"));

        var response = await SignedInClient().GetAsync("api/subscription-plans");

        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.IsFalse((await response.Content.ReadAsStringAsync()).Contains("Maxio"));
    }

    private HttpClient SignedInClient()
    {
        var client = _application.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", ApiTokenHelper.GetNormalUserToken());
        return client;
    }

    private static StringContent Json(string body) => new(body, Encoding.UTF8, "application/json");

    private static async Task<JsonElement> ReadAsync(HttpResponseMessage response) =>
        JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;
}
