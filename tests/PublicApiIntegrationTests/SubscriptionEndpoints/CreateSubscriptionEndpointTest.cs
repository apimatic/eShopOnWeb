using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.eShopWeb;
using Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class CreateSubscriptionEndpointTest
{
    private const string DemoCustomerReference = "eshop:demouser@microsoft.com";

    private static StringContent Json(object value)
    {
        return new StringContent(JsonSerializer.Serialize(value), Encoding.UTF8, "application/json");
    }

    private static async Task<CreateSubscriptionResponse> ReadAsync(HttpResponseMessage response)
    {
        return (await response.Content.ReadAsStringAsync()).FromJson<CreateSubscriptionResponse>()!;
    }

    [TestMethod]
    public async Task ReturnsUnauthorizedWithoutToken()
    {
        using var factory = new SubscriptionApiFactory();

        var response = await factory.CreateAnonymousClient().PostAsync("api/subscriptions", Json(new { planHandle = "eshop-pro" }));

        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.AreEqual(0, factory.Maxio.Requests.Count);
    }

    [TestMethod]
    public async Task ReturnsUnauthorizedForATokenOfAnAccountThatDoesNotExist()
    {
        using var factory = new SubscriptionApiFactory();
        var client = factory.CreateClientFor(ApiTokenHelper.GetTokenFor("ghost@microsoft.com"));

        var response = await client.PostAsync("api/subscriptions", Json(new { planHandle = "eshop-pro" }));

        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.AreEqual(0, factory.Maxio.Customers.Count);
    }

    [TestMethod]
    public async Task CreatesTheMaxioCustomerAndSubscriptionAndConfirmsPlanPriceStateAndNextBillingDate()
    {
        using var factory = new SubscriptionApiFactory();
        var client = factory.CreateClientFor(ApiTokenHelper.GetNormalUserToken());

        var response = await client.PostAsync("api/subscriptions", Json(new { planHandle = "eshop-pro" }));

        Assert.AreEqual(HttpStatusCode.Created, response.StatusCode);
        var model = await ReadAsync(response);
        Assert.IsTrue(model.Created);
        Assert.AreEqual("eshop-pro", model.Subscription.PlanHandle);
        Assert.AreEqual("Pro Plan", model.Subscription.PlanName);
        Assert.AreEqual(299.00m, model.Subscription.Price);
        Assert.AreEqual("USD", model.Subscription.Currency);
        Assert.AreEqual("active", model.Subscription.State);
        Assert.AreEqual(new DateTimeOffset(2027, 1, 23, 20, 47, 35, TimeSpan.FromHours(5)), model.Subscription.NextBillingAt);

        var customer = factory.Maxio.Customers.Single();
        Assert.AreEqual(DemoCustomerReference, (string?)customer["reference"]);
        Assert.AreEqual("demouser@microsoft.com", (string?)customer["email"]);
        Assert.AreEqual("demouser", (string?)customer["first_name"]);

        var subscription = factory.Maxio.Subscriptions.Single();
        Assert.AreEqual(model.Subscription.Id, (long)subscription["id"]!);
        Assert.AreEqual($"{DemoCustomerReference}:eshop-pro:1", (string?)subscription["reference"]);
        Assert.AreEqual("remittance", (string?)subscription["payment_collection_method"]);
    }

    [TestMethod]
    public async Task RepeatingTheRequestReturnsTheSameSubscriptionWithOk()
    {
        using var factory = new SubscriptionApiFactory();
        var client = factory.CreateClientFor(ApiTokenHelper.GetNormalUserToken());
        var first = await ReadAsync(await client.PostAsync("api/subscriptions", Json(new { planHandle = "eshop-pro" })));

        var response = await client.PostAsync("api/subscriptions", Json(new { planHandle = "eshop-pro" }));

        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        var second = await ReadAsync(response);
        Assert.IsFalse(second.Created);
        Assert.AreEqual(first.Subscription.Id, second.Subscription.Id);
        Assert.AreEqual(1, factory.Maxio.Customers.Count);
        Assert.AreEqual(1, factory.Maxio.Subscriptions.Count);
    }

    [TestMethod]
    public async Task ADoubleClickNeverCreatesTwoCustomersOrSubscriptions()
    {
        using var factory = new SubscriptionApiFactory();
        factory.Maxio.WriteDelay = TimeSpan.FromMilliseconds(50);
        var client = factory.CreateClientFor(ApiTokenHelper.GetNormalUserToken());

        var responses = await Task.WhenAll(Enumerable.Range(0, 6)
            .Select(_ => client.PostAsync("api/subscriptions", Json(new { planHandle = "eshop-pro" }))));

        Assert.AreEqual(1, responses.Count(r => r.StatusCode == HttpStatusCode.Created));
        Assert.AreEqual(5, responses.Count(r => r.StatusCode == HttpStatusCode.OK));
        var models = await Task.WhenAll(responses.Select(ReadAsync));
        Assert.AreEqual(1, models.Select(m => m.Subscription.Id).Distinct().Count());
        Assert.AreEqual(1, factory.Maxio.Customers.Count);
        Assert.AreEqual(1, factory.Maxio.Subscriptions.Count);
    }

    [TestMethod]
    public async Task ARestartedApplicationFindsTheExistingSubscriptionInMaxio()
    {
        using var beforeRestart = new SubscriptionApiFactory();
        var first = await ReadAsync(await beforeRestart.CreateClientFor(ApiTokenHelper.GetNormalUserToken())
            .PostAsync("api/subscriptions", Json(new { planHandle = "eshop-pro" })));

        // A second host with empty local state, talking to the same Maxio site.
        using var afterRestart = new SubscriptionApiFactory();
        afterRestart.Maxio.Customers.AddRange(beforeRestart.Maxio.Customers);
        afterRestart.Maxio.Subscriptions.AddRange(beforeRestart.Maxio.Subscriptions);
        var response = await afterRestart.CreateClientFor(ApiTokenHelper.GetTokenFor("DemoUser@Microsoft.com"))
            .PostAsync("api/subscriptions", Json(new { planHandle = "eshop-pro" }));

        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        Assert.AreEqual(first.Subscription.Id, (await ReadAsync(response)).Subscription.Id);
        Assert.AreEqual(1, afterRestart.Maxio.Customers.Count);
        Assert.AreEqual(1, afterRestart.Maxio.Subscriptions.Count);
    }

    [TestMethod]
    public async Task EachShopperGetsTheirOwnCustomer()
    {
        using var factory = new SubscriptionApiFactory();

        var demo = await factory.CreateClientFor(ApiTokenHelper.GetNormalUserToken()).PostAsync("api/subscriptions", Json(new { planHandle = "basic-plan" }));
        var admin = await factory.CreateClientFor(ApiTokenHelper.GetAdminUserToken()).PostAsync("api/subscriptions", Json(new { planHandle = "basic-plan" }));

        Assert.AreEqual(HttpStatusCode.Created, demo.StatusCode);
        Assert.AreEqual(HttpStatusCode.Created, admin.StatusCode);
        CollectionAssert.AreEquivalent(
            new[] { DemoCustomerReference, "eshop:admin@microsoft.com" },
            factory.Maxio.Customers.Select(c => (string?)c["reference"]).ToArray());
        Assert.AreEqual(2, factory.Maxio.Subscriptions.Count);
    }

    [TestMethod]
    public async Task UsesTheConfiguredDefaultPlanWhenTheBodyIsEmpty()
    {
        using var factory = new SubscriptionApiFactory { ConfigureMaxio = o => o.DefaultPlanHandle = "basic-plan" };
        var client = factory.CreateClientFor(ApiTokenHelper.GetNormalUserToken());

        var response = await client.PostAsync("api/subscriptions", null);

        Assert.AreEqual(HttpStatusCode.Created, response.StatusCode);
        Assert.AreEqual("basic-plan", (await ReadAsync(response)).Subscription.PlanHandle);
    }

    [TestMethod]
    public async Task ReturnsUnprocessableEntityWhenNoPlanIsNamedAndNoDefaultIsConfigured()
    {
        using var factory = new SubscriptionApiFactory();
        var client = factory.CreateClientFor(ApiTokenHelper.GetNormalUserToken());

        var response = await client.PostAsync("api/subscriptions", Json(new { }));

        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        StringAssert.Contains(await response.Content.ReadAsStringAsync(), "planHandle is required");
        Assert.AreEqual(0, factory.Maxio.Customers.Count);
    }

    [TestMethod]
    [DataRow("no-such-plan")]
    [DataRow("retired-plan")]
    public async Task ReturnsBadRequestForAPlanThatIsNotOffered(string planHandle)
    {
        using var factory = new SubscriptionApiFactory();
        var client = factory.CreateClientFor(ApiTokenHelper.GetNormalUserToken());

        var response = await client.PostAsync("api/subscriptions", Json(new { planHandle }));

        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
        StringAssert.Contains(await response.Content.ReadAsStringAsync(), "is not available");
        Assert.AreEqual(0, factory.Maxio.Customers.Count);
        Assert.AreEqual(0, factory.Maxio.Subscriptions.Count);
    }

    [TestMethod]
    public async Task ReturnsUnprocessableEntityForAPlanThatNeedsAPaymentMethod()
    {
        using var factory = new SubscriptionApiFactory();
        var client = factory.CreateClientFor(ApiTokenHelper.GetNormalUserToken());

        var response = await client.PostAsync("api/subscriptions", Json(new { planHandle = "card-only" }));

        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        Assert.AreEqual(0, factory.Maxio.Subscriptions.Count);
    }

    [TestMethod]
    public async Task ReturnsUnprocessableEntityWithMaxiosReasonWhenMaxioRejectsTheSignup()
    {
        using var factory = new SubscriptionApiFactory();
        factory.Maxio.RejectedProducts.Add("eshop-pro");
        var client = factory.CreateClientFor(ApiTokenHelper.GetNormalUserToken());

        var response = await client.PostAsync("api/subscriptions", Json(new { planHandle = "eshop-pro" }));

        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        StringAssert.Contains(await response.Content.ReadAsStringAsync(), "No payment method was on file");
        Assert.AreEqual(0, factory.Maxio.Subscriptions.Count);
    }

    [TestMethod]
    public async Task ReturnsServiceUnavailableWhenMaxioIsDownAndSucceedsOnRetryWithoutDuplicates()
    {
        using var factory = new SubscriptionApiFactory();
        var client = factory.CreateClientFor(ApiTokenHelper.GetNormalUserToken());

        factory.Maxio.FailWith = HttpStatusCode.ServiceUnavailable;
        var failed = await client.PostAsync("api/subscriptions", Json(new { planHandle = "eshop-pro" }));
        factory.Maxio.FailWith = null;
        var retried = await client.PostAsync("api/subscriptions", Json(new { planHandle = "eshop-pro" }));

        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, failed.StatusCode);
        Assert.AreEqual(HttpStatusCode.Created, retried.StatusCode);
        Assert.AreEqual(1, factory.Maxio.Customers.Count);
        Assert.AreEqual(1, factory.Maxio.Subscriptions.Count);
    }

    [TestMethod]
    public async Task ReturnsBadRequestForMalformedJson()
    {
        using var factory = new SubscriptionApiFactory();
        var client = factory.CreateClientFor(ApiTokenHelper.GetNormalUserToken());

        var response = await client.PostAsync("api/subscriptions", new StringContent("{not json", Encoding.UTF8, "application/json"));

        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.AreEqual(0, factory.Maxio.Requests.Count);
    }
}
