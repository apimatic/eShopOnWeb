using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.eShopWeb;
using Microsoft.eShopWeb.PublicApi.Billing;
using Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;
using Microsoft.Extensions.Configuration;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class SubscriptionEndpointsTest
{
    private static HttpClient ClientFor(FakeMaxioApplication app, string token)
    {
        var client = app.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    private static StringContent Subscribe(string planHandle) =>
        new(JsonSerializer.Serialize(new { planHandle }), Encoding.UTF8, "application/json");

    [TestMethod]
    public async Task EndpointsRequireAJwt()
    {
        using var app = new FakeMaxioApplication();
        var client = app.CreateClient();

        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.GetAsync("api/subscription-plans")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.GetAsync("api/my-subscriptions")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.PostAsync("api/subscriptions", Subscribe("eshop-pro"))).StatusCode);
        Assert.AreEqual(0, app.Maxio.Requests.Count);
    }

    [TestMethod]
    public async Task ListsPlansOfTheConfiguredFamily()
    {
        using var app = new FakeMaxioApplication();
        var client = ClientFor(app, ApiTokenHelper.GetNormalUserToken());

        var response = await client.GetAsync("api/subscription-plans");
        response.EnsureSuccessStatusCode();
        var model = (await response.Content.ReadAsStringAsync()).FromJson<ListSubscriptionPlansResponse>()!;

        CollectionAssert.AreEquivalent(new[] { "eshop-pro", "basic-plan" }, model.Plans.Select(p => p.Handle).ToArray());
        Assert.AreEqual(299m, model.Plans.Single(p => p.Handle == "eshop-pro").Price);
        Assert.IsFalse(model.Truncated);
        Assert.AreEqual(1, app.Maxio.CountRequests("GET", "/product_families/handle%3Atest-family/products.json"));
    }

    [TestMethod]
    public async Task SubscribeCreatesCustomerAndSubscriptionThenRepeatsReturnTheSameOne()
    {
        using var app = new FakeMaxioApplication();
        var client = ClientFor(app, ApiTokenHelper.GetNormalUserToken());

        var first = await client.PostAsync("api/subscriptions", Subscribe("eshop-pro"));
        Assert.AreEqual(HttpStatusCode.Created, first.StatusCode);
        var created = (await first.Content.ReadAsStringAsync()).FromJson<CreateSubscriptionResponse>()!;
        Assert.IsTrue(created.Created);
        Assert.AreEqual("eshop-pro", created.Subscription.PlanHandle);
        Assert.AreEqual(299m, created.Subscription.Price);
        Assert.AreEqual("active", created.Subscription.State);
        Assert.IsNotNull(created.Subscription.NextBillingAt);
        Assert.AreEqual("remittance", created.Subscription.PaymentCollectionMethod);

        var again = await client.PostAsync("api/subscriptions", Subscribe("eshop-pro"));
        Assert.AreEqual(HttpStatusCode.OK, again.StatusCode);
        var repeated = (await again.Content.ReadAsStringAsync()).FromJson<CreateSubscriptionResponse>()!;
        Assert.IsFalse(repeated.Created);
        Assert.AreEqual(created.Subscription.Id, repeated.Subscription.Id);

        Assert.AreEqual(1, app.Maxio.CustomerCount);
        Assert.AreEqual(1, app.Maxio.SubscriptionCount);

        // The outgoing create carries the key, the plan handle, the converged customer id and invoice collection.
        var sent = JsonDocument.Parse(app.Maxio.Requests.Single(r => r.Method == "POST" && r.Path == "/subscriptions.json").Body!)
            .RootElement.GetProperty("subscription");
        Assert.AreEqual("demouser@microsoft.com:eshop-pro", sent.GetProperty("reference").GetString());
        Assert.AreEqual("eshop-pro", sent.GetProperty("product_handle").GetString());
        Assert.AreEqual("remittance", sent.GetProperty("payment_collection_method").GetString());
        Assert.IsTrue(sent.TryGetProperty("customer_id", out _));

        var mine = (await (await client.GetAsync("api/my-subscriptions")).Content.ReadAsStringAsync()).FromJson<ListMySubscriptionsResponse>()!;
        Assert.AreEqual(1, mine.Subscriptions.Count);
        Assert.AreEqual(created.Subscription.Id, mine.Subscriptions[0].Id);
    }

    [TestMethod]
    public async Task ConcurrentDoubleSubmitYieldsOneCustomerOneSubscriptionAndSuccessForEveryCaller()
    {
        using var app = new FakeMaxioApplication();
        var client = ClientFor(app, ApiTokenHelper.GetNormalUserToken());

        var responses = await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => client.PostAsync("api/subscriptions", Subscribe("basic-plan"))));

        Assert.IsTrue(responses.All(r => r.IsSuccessStatusCode), string.Join(",", responses.Select(r => (int)r.StatusCode)));
        Assert.AreEqual(1, responses.Count(r => r.StatusCode == HttpStatusCode.Created));
        var ids = new HashSet<int>();
        foreach (var r in responses)
        {
            ids.Add((await r.Content.ReadAsStringAsync()).FromJson<CreateSubscriptionResponse>()!.Subscription.Id);
        }
        Assert.AreEqual(1, ids.Count);
        Assert.AreEqual(1, app.Maxio.CustomerCount);
        Assert.AreEqual(1, app.Maxio.SubscriptionCount);
        Assert.AreEqual(1, app.Maxio.CountRequests("POST", "/customers.json"));
        Assert.AreEqual(1, app.Maxio.CountRequests("POST", "/subscriptions.json"));
    }

    [TestMethod]
    public async Task ConnectionDroppedAfterTheProviderActedIsSettledAsSuccessWithoutResending()
    {
        using var app = new FakeMaxioApplication();
        app.Maxio.DropConnectionAfterCreatingSubscription = true;
        var client = ClientFor(app, ApiTokenHelper.GetNormalUserToken());

        var response = await client.PostAsync("api/subscriptions", Subscribe("eshop-pro"));

        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        var model = (await response.Content.ReadAsStringAsync()).FromJson<CreateSubscriptionResponse>()!;
        Assert.AreEqual("eshop-pro", model.Subscription.PlanHandle);
        Assert.AreEqual(1, app.Maxio.SubscriptionCount);
        Assert.AreEqual(1, app.Maxio.CountRequests("POST", "/subscriptions.json")); // the SDK did not resend the POST
    }

    [TestMethod]
    public async Task UnknownPlanIsRejectedBeforeAnyWrite()
    {
        using var app = new FakeMaxioApplication();
        var client = ClientFor(app, ApiTokenHelper.GetNormalUserToken());

        var response = await client.PostAsync("api/subscriptions", Subscribe("not-a-plan"));

        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.AreEqual(0, app.Maxio.Requests.Count(r => r.Method == "POST"));
    }

    [TestMethod]
    public async Task MissingPlanHandleIsABadRequest()
    {
        using var app = new FakeMaxioApplication();
        var client = ClientFor(app, ApiTokenHelper.GetNormalUserToken());

        var response = await client.PostAsync("api/subscriptions", new StringContent("{}", Encoding.UTF8, "application/json"));

        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.AreEqual(0, app.Maxio.Requests.Count);
    }

    [TestMethod]
    public async Task ProviderRefusalIsSurfacedAs422WithItsReasons()
    {
        using var app = new FakeMaxioApplication();
        app.Maxio.RejectSubscriptionWith = new[] { "No payment method was on file for the $299.00 balance" };
        var client = ClientFor(app, ApiTokenHelper.GetNormalUserToken());

        var response = await client.PostAsync("api/subscriptions", Subscribe("eshop-pro"));

        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        StringAssert.Contains(await response.Content.ReadAsStringAsync(), "No payment method was on file");
        Assert.AreEqual(0, app.Maxio.SubscriptionCount);
    }

    [TestMethod]
    public async Task MySubscriptionsIsEmptyForAShopperWithoutABillingCustomer()
    {
        using var app = new FakeMaxioApplication();
        var client = ClientFor(app, ApiTokenHelper.GetAdminUserToken());

        var response = await client.GetAsync("api/my-subscriptions");

        response.EnsureSuccessStatusCode();
        Assert.AreEqual(0, (await response.Content.ReadAsStringAsync()).FromJson<ListMySubscriptionsResponse>()!.Subscriptions.Count);
        Assert.AreEqual(0, app.Maxio.CustomerCount);
    }
}

[TestClass]
public class MaxioSettingsTest
{
    [TestMethod]
    public void MissingOrBlankRequiredSettingsFailValidationNamingTheKeyNotTheValue()
    {
        var result = new MaxioSettingsValidator().Validate(null, new MaxioSettings { ApiKey = "  ", Subdomain = null, ProductFamilyHandle = "" });

        Assert.IsTrue(result.Failed);
        StringAssert.Contains(result.FailureMessage, "Maxio:ApiKey");
        StringAssert.Contains(result.FailureMessage, "Maxio:Subdomain");
        StringAssert.Contains(result.FailureMessage, "Maxio:ProductFamilyHandle");
    }

    [TestMethod]
    public void BaseUrlOverrideReplacesTheSubdomainRequirement()
    {
        var result = new MaxioSettingsValidator().Validate(null, new MaxioSettings { ApiKey = "k", ProductFamilyHandle = "f", BaseUrl = "https://billing.example.com" });

        Assert.IsTrue(result.Succeeded);
    }

    [TestMethod]
    public void SubdomainMustBeABareLabel()
    {
        var result = new MaxioSettingsValidator().Validate(null, new MaxioSettings { ApiKey = "k", ProductFamilyHandle = "f", Subdomain = "evil.example.com/x" });

        Assert.IsTrue(result.Failed);
    }

    [TestMethod]
    public void HostRefusesToStartWithoutAnApiKey()
    {
        using var app = new FakeMaxioApplication().WithWebHostBuilder(b =>
            b.ConfigureAppConfiguration((_, c) => c.AddInMemoryCollection(new Dictionary<string, string?> { ["Maxio:ApiKey"] = "" })));

        var ex = Assert.ThrowsException<Microsoft.Extensions.Options.OptionsValidationException>(() => app.CreateClient());
        StringAssert.Contains(ex.Message, "Maxio:ApiKey");
    }

    [TestMethod]
    public void NamesAreDerivedFromTheEmailLocalPart()
    {
        Assert.AreEqual(("Jane", "Doe"), Subscriber.NamesFrom("jane.doe@example.com"));
        Assert.AreEqual(("Demouser", "Customer"), Subscriber.NamesFrom("demouser@microsoft.com"));
    }
}
