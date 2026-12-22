using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.eShopWeb;
using Microsoft.eShopWeb.PublicApi.MaxioBilling;
using Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class CreateSubscriptionEndpointTest
{
    private static readonly FakeSubscriptionBillingService Fake = new();
    private static WebApplicationFactory<Program>? _factory;

    [TestInitialize]
    public void Initialize()
    {
        Fake.Reset();
        _factory ??= SubscriptionTestHost.CreateFactory(Fake);
    }

    private static HttpClient CreateAuthorizedClient()
        => SubscriptionTestHost.CreateClient(_factory!, ApiTokenHelper.GetNormalUserToken());

    private static StringContent JsonContent(string json) =>
        new(json, Encoding.UTF8, "application/json");

    [TestMethod]
    public async Task ReturnsUnauthorizedWithoutToken()
    {
        var client = SubscriptionTestHost.CreateClient(_factory!);

        var response = await client.PostAsync("/api/subscriptions", JsonContent("""{"productHandle":"eshop-pro"}"""));

        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    public async Task SubscribesUsingIdentityFromToken()
    {
        var client = CreateAuthorizedClient();

        var response = await client.PostAsync("/api/subscriptions", JsonContent("""{"productHandle":"eshop-pro"}"""));

        response.EnsureSuccessStatusCode();

        // The caller identity must come from the JWT name claim, never the request body.
        CollectionAssert.AreEqual(
            new List<string> { "demouser@microsoft.com|eshop-pro" },
            Fake.SubscribeCalls);

        var body = await response.Content.ReadAsStringAsync();
        var model = body.FromJson<CreateSubscriptionResponse>();

        Assert.IsNotNull(model);
        Assert.IsTrue(model!.IsNew);
        Assert.AreEqual(95842969, model.Subscription.Id);
        Assert.AreEqual("active", model.Subscription.State);
        Assert.AreEqual("eshop-pro", model.Subscription.PlanHandle);
        Assert.AreEqual(29900, model.Subscription.PriceInCents);
        Assert.AreEqual(new System.DateTimeOffset(2027, 1, 22, 0, 0, 0, System.TimeSpan.Zero), model.Subscription.NextBillingDate);
        Assert.AreEqual(100430126, model.Customer.Id);
        Assert.AreEqual("demouser@microsoft.com", model.Customer.Reference);
    }

    [TestMethod]
    public async Task ReturnsBadRequestWhenProductHandleIsMissing()
    {
        var client = CreateAuthorizedClient();

        var response = await client.PostAsync("/api/subscriptions", JsonContent("{}"));

        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.AreEqual(0, Fake.SubscribeCalls.Count);

        var body = await response.Content.ReadAsStringAsync();
        var model = body.FromJson<ErrorResponse>();
        Assert.IsNotNull(model);
        Assert.AreEqual(1, model!.Errors.Count);
        StringAssert.Contains(model.Errors[0], "handle");
    }

    [TestMethod]
    public async Task ReturnsNotFoundWhenPlanIsUnknown()
    {
        Fake.SubscribeException = new MaxioBillingException(
            "Plan 'nope' was not found in product family 'eshop-subscribe'.",
            statusCode: 404);

        var client = CreateAuthorizedClient();

        var response = await client.PostAsync("/api/subscriptions", JsonContent("""{"productHandle":"nope"}"""));

        Assert.AreEqual(HttpStatusCode.NotFound, response.StatusCode);
        var body = await response.Content.ReadAsStringAsync();
        var model = body.FromJson<ErrorResponse>();
        Assert.IsNotNull(model);
        StringAssert.Contains(model!.Errors[0], "eshop-subscribe");
    }

    [TestMethod]
    public async Task ReturnsUpstreamUnprocessableEntityVerbatim()
    {
        Fake.SubscribeException = new MaxioBillingException(
            "Maxio API call 'createSubscription' failed with status 422.",
            statusCode: 422,
            errors: new List<string> { "No payment method was on file for the $29.00 balance" });

        var client = CreateAuthorizedClient();

        var response = await client.PostAsync("/api/subscriptions", JsonContent("""{"productHandle":"eshop-pro"}"""));

        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        var body = await response.Content.ReadAsStringAsync();
        var model = body.FromJson<ErrorResponse>();
        Assert.IsNotNull(model);
        StringAssert.Contains(model!.Errors.Single(), "No payment method");
    }

    [TestMethod]
    public async Task ReturnsServerErrorWithErrorsWhenMaxioIsMisconfigured()
    {
        Fake.SubscribeException = new MaxioConfigurationException("Maxio billing is not configured.");

        var client = CreateAuthorizedClient();

        var response = await client.PostAsync("/api/subscriptions", JsonContent("""{"productHandle":"eshop-pro"}"""));

        Assert.AreEqual(HttpStatusCode.InternalServerError, response.StatusCode);
        var body = await response.Content.ReadAsStringAsync();
        var model = body.FromJson<ErrorResponse>();
        Assert.IsNotNull(model);
        Assert.AreEqual(1, model!.Errors.Count);
    }
}