using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading.Tasks;
using BlazorShared.Models;
using Microsoft.eShopWeb;
using Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class CreateSubscriptionEndpointTest
{
    private const string DemoUser = "demouser@microsoft.com";

    [TestMethod]
    public async Task ReturnsUnauthorizedWithoutToken()
    {
        using var api = new SubscriptionApiFactory();

        var response = await api.CreateClient().PostAsync("api/subscriptions", Json("""{"planHandle":"pro"}"""));

        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.AreEqual(0, api.Maxio.Calls.Count);
    }

    [TestMethod]
    public async Task SubscribesTheCallerAndConfirmsPlanPriceStateAndNextBillingDate()
    {
        using var api = new SubscriptionApiFactory();
        var client = api.CreateClientFor(ApiTokenHelper.GetNormalUserToken());

        var response = await client.PostAsync("api/subscriptions", Json("""{"planHandle":"pro"}"""));

        Assert.AreEqual(HttpStatusCode.Created, response.StatusCode);
        var model = (await response.Content.ReadAsStringAsync()).FromJson<CreateSubscriptionResponse>();
        Assert.IsFalse(model!.AlreadySubscribed);
        Assert.AreEqual("pro", model.Subscription.PlanHandle);
        Assert.AreEqual("Pro Plan", model.Subscription.PlanName);
        Assert.AreEqual(299.00m, model.Subscription.Price);
        Assert.AreEqual("USD", model.Subscription.Currency);
        Assert.AreEqual("active", model.Subscription.State);
        Assert.IsTrue(model.Subscription.IsCurrent);
        Assert.AreEqual(new DateTimeOffset(2027, 1, 23, 20, 47, 4, TimeSpan.FromHours(5)), model.Subscription.NextBillingDate);

        // Maxio holds one customer keyed on the shopper's buyer id, and one invoice-billed subscription.
        var customer = api.Maxio.Customers.Single();
        Assert.AreEqual(DemoUser, customer.Reference);
        Assert.AreEqual(DemoUser, customer.Email);
        var subscription = api.Maxio.Subscriptions.Single();
        Assert.AreEqual(model.Subscription.Id, subscription.Id);
        Assert.AreEqual(customer.Id, subscription.Customer.Id);
        Assert.AreEqual("remittance", subscription.PaymentCollectionMethod);
    }

    [TestMethod]
    public async Task RepeatingTheRequestReturnsTheSameSubscriptionWithoutCreatingAnother()
    {
        using var api = new SubscriptionApiFactory();
        var client = api.CreateClientFor(ApiTokenHelper.GetNormalUserToken());
        var first = await Subscribe(client, "pro");

        var response = await client.PostAsync("api/subscriptions", Json("""{"planHandle":"pro"}"""));

        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        var second = (await response.Content.ReadAsStringAsync()).FromJson<CreateSubscriptionResponse>();
        Assert.IsTrue(second!.AlreadySubscribed);
        Assert.AreEqual(first.Subscription.Id, second.Subscription.Id);
        Assert.AreEqual(1, api.Maxio.Customers.Count);
        Assert.AreEqual(1, api.Maxio.Subscriptions.Count);
    }

    [TestMethod]
    public async Task DoubleClickCreatesExactlyOneCustomerAndOneSubscription()
    {
        using var api = new SubscriptionApiFactory();
        var client = api.CreateClientFor(ApiTokenHelper.GetNormalUserToken());

        var responses = await Task.WhenAll(Enumerable.Range(0, 8)
            .Select(_ => Task.Run(() => client.PostAsync("api/subscriptions", Json("""{"planHandle":"pro"}""")))));

        Assert.AreEqual(1, responses.Count(r => r.StatusCode == HttpStatusCode.Created));
        Assert.AreEqual(7, responses.Count(r => r.StatusCode == HttpStatusCode.OK));
        Assert.AreEqual(1, api.Maxio.Customers.Count);
        Assert.AreEqual(1, api.Maxio.Subscriptions.Count);
    }

    [TestMethod]
    public async Task RetryAfterALostResponseFindsTheSubscriptionInsteadOfCreatingASecond()
    {
        using var api = new SubscriptionApiFactory();
        var client = api.CreateClientFor(ApiTokenHelper.GetNormalUserToken());
        api.Maxio.LoseNextSignupResponse = true;

        var failed = await client.PostAsync("api/subscriptions", Json("""{"planHandle":"pro"}"""));
        var retried = await client.PostAsync("api/subscriptions", Json("""{"planHandle":"pro"}"""));

        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, failed.StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, retried.StatusCode);
        Assert.AreEqual(1, api.Maxio.Subscriptions.Count);
        // The create itself was sent once; the application never repeats a write on its own.
        Assert.AreEqual(1, api.Maxio.Calls["POST /subscriptions.json"]);
    }

    [TestMethod]
    public async Task SubscribingAgainAfterCancellationCreatesANewSubscription()
    {
        using var api = new SubscriptionApiFactory();
        var client = api.CreateClientFor(ApiTokenHelper.GetNormalUserToken());
        var first = await Subscribe(client, "pro");
        api.Maxio.Cancel(first.Subscription.Id);

        var response = await client.PostAsync("api/subscriptions", Json("""{"planHandle":"pro"}"""));

        Assert.AreEqual(HttpStatusCode.Created, response.StatusCode);
        Assert.AreEqual(2, api.Maxio.Subscriptions.Count);
        Assert.AreEqual(2, api.Maxio.Subscriptions.Select(s => s.Reference).Distinct().Count());
    }

    [TestMethod]
    public async Task EachUserGetsTheirOwnCustomerAndSubscription()
    {
        using var api = new SubscriptionApiFactory();

        await Subscribe(api.CreateClientFor(ApiTokenHelper.GetNormalUserToken()), "pro");
        await Subscribe(api.CreateClientFor(ApiTokenHelper.GetAdminUserToken()), "pro");

        CollectionAssert.AreEquivalent(
            new[] { DemoUser, "admin@microsoft.com" },
            api.Maxio.Customers.Select(c => c.Reference).ToArray());
        Assert.AreEqual(2, api.Maxio.Subscriptions.Count);
    }

    [TestMethod]
    public async Task TokenIssuedForDifferentlyCasedUserNameMapsToTheSameCustomer()
    {
        using var api = new SubscriptionApiFactory();
        await Subscribe(api.CreateClientFor(ApiTokenHelper.GetNormalUserToken()), "pro");

        var response = await api.CreateClientFor(ApiTokenHelper.GetUserToken("DemoUser@Microsoft.com"))
            .PostAsync("api/subscriptions", Json("""{"planHandle":"pro"}"""));

        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        Assert.AreEqual(1, api.Maxio.Customers.Count);
        Assert.AreEqual(1, api.Maxio.Subscriptions.Count);
    }

    [TestMethod]
    public async Task ReturnsNotFoundForAPlanThatIsNotOnSale()
    {
        using var api = new SubscriptionApiFactory();

        var response = await api.CreateClientFor(ApiTokenHelper.GetNormalUserToken())
            .PostAsync("api/subscriptions", Json("""{"planHandle":"enterprise"}"""));

        Assert.AreEqual(HttpStatusCode.NotFound, response.StatusCode);
        Assert.AreEqual(0, api.Maxio.Customers.Count);
    }

    [TestMethod]
    [DataRow("{}")]
    [DataRow("""{"planHandle":"  "}""")]
    [DataRow("{not json")]
    public async Task ReturnsBadRequestWhenThePlanIsNotNamed(string body)
    {
        using var api = new SubscriptionApiFactory();

        var response = await api.CreateClientFor(ApiTokenHelper.GetNormalUserToken()).PostAsync("api/subscriptions", Json(body));

        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.AreEqual(0, api.Maxio.Calls.Count);
    }

    [TestMethod]
    public async Task ReturnsUnprocessableEntityWithMaxiosReasonWhenTheSignupIsRejected()
    {
        using var api = new SubscriptionApiFactory();
        api.Maxio.RejectSignupsWith = "No payment method was on file for the $299.00 balance";

        var response = await api.CreateClientFor(ApiTokenHelper.GetNormalUserToken())
            .PostAsync("api/subscriptions", Json("""{"planHandle":"pro"}"""));

        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        var error = (await response.Content.ReadAsStringAsync()).FromJson<ErrorDetails>();
        Assert.AreEqual("No payment method was on file for the $299.00 balance", error!.Message);
        Assert.AreEqual(0, api.Maxio.Subscriptions.Count);
    }

    [TestMethod]
    public async Task ReturnsUnauthorizedWhenTheTokenNamesNoAccount()
    {
        using var api = new SubscriptionApiFactory();

        var response = await api.CreateClientFor(ApiTokenHelper.GetUserToken("ghost@example.com"))
            .PostAsync("api/subscriptions", Json("""{"planHandle":"pro"}"""));

        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.AreEqual(0, api.Maxio.Customers.Count);
    }

    private static async Task<CreateSubscriptionResponse> Subscribe(HttpClient client, string planHandle)
    {
        var response = await client.PostAsync("api/subscriptions", Json($$"""{"planHandle":"{{planHandle}}"}"""));
        Assert.AreEqual(HttpStatusCode.Created, response.StatusCode);
        return (await response.Content.ReadAsStringAsync()).FromJson<CreateSubscriptionResponse>()!;
    }

    private static StringContent Json(string body) => new(body, Encoding.UTF8, "application/json");
}
