using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.Extensions.Options;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class SubscriptionEndpointsTest
{
    [TestMethod]
    [DataRow("GET", "api/subscription-plans")]
    [DataRow("POST", "api/subscriptions")]
    [DataRow("GET", "api/my-subscriptions")]
    public async Task RequiresAToken(string method, string route)
    {
        using var api = new SubscriptionApi();
        var request = new HttpRequestMessage(new HttpMethod(method), route) { Content = JsonContent.Create(new { planHandle = "test-pro" }) };

        var response = await api.CreateApiClient().SendAsync(request);

        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.AreEqual(0, api.Maxio.Requests.Count);
    }

    [TestMethod]
    public async Task ListsThePlansOfTheConfiguredFamilyAtTheConfiguredAddress()
    {
        using var api = new SubscriptionApi();
        var shopper = await api.NewShopperAsync();

        var body = await shopper.Client.GetFromJsonAsync<JsonElement>("api/subscription-plans");

        var pro = body.GetProperty("subscriptionPlans")[0];
        Assert.AreEqual("test-pro", pro.GetProperty("handle").GetString());
        Assert.AreEqual(299m, pro.GetProperty("price").GetDecimal());
        Assert.AreEqual("month", pro.GetProperty("intervalUnit").GetString());
        Assert.IsFalse(body.GetProperty("truncated").GetBoolean());
        StringAssert.StartsWith(api.Maxio.Requests.Single().Uri.ToString(), "http://maxio.test/base/product_families/");
    }

    [TestMethod]
    public async Task DerivesTheAddressFromTheSubdomainWhenNoBaseUrlIsSet()
    {
        using var api = new SubscriptionApi(("Maxio:BaseUrl", ""), ("Maxio:Subdomain", "acme"));
        var shopper = await api.NewShopperAsync();

        await shopper.Client.GetAsync("api/subscription-plans");

        Assert.AreEqual("acme.chargify.com", api.Maxio.Requests.Single().Uri.Host);
    }

    [TestMethod]
    public void RefusesToStartWithoutAnApiKey()
    {
        using var api = new SubscriptionApi(("Maxio:ApiKey", " "));

        var exception = Assert.ThrowsException<OptionsValidationException>(() => api.CreateClient());

        StringAssert.Contains(exception.Message, "Maxio:ApiKey");
    }

    [TestMethod]
    public async Task SubscribesOnceAndShowsItInTheAccount()
    {
        using var api = new SubscriptionApi();
        var shopper = await api.NewShopperAsync();
        Assert.AreEqual(0, (await shopper.SubscriptionsAsync()).Count);

        var first = await shopper.SubscribeAsync();
        var second = await shopper.SubscribeAsync();

        Assert.AreEqual(HttpStatusCode.Created, first.StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, second.StatusCode);
        var subscription = (await first.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("subscription");
        Assert.AreEqual("test-pro", subscription.GetProperty("planHandle").GetString());
        Assert.AreEqual(299m, subscription.GetProperty("price").GetDecimal());
        Assert.AreEqual("active", subscription.GetProperty("state").GetString());
        Assert.AreEqual(2030, subscription.GetProperty("nextBillingAt").GetDateTimeOffset().Year);
        Assert.AreEqual(1, api.Maxio.Posts("customers"));
        Assert.AreEqual(1, api.Maxio.Posts("subscriptions"));
        Assert.AreEqual(1, (await shopper.SubscriptionsAsync()).Count);

        var sent = api.Maxio.Requests.Single(r => r.Method == HttpMethod.Post && r.Uri.AbsolutePath.EndsWith("/subscriptions.json")).Body!;
        StringAssert.Contains(sent, "\"payment_collection_method\":\"remittance\"");
        StringAssert.Contains(sent, "\"product_handle\":\"test-pro\"");
    }

    [TestMethod]
    public async Task ConcurrentRequestsCreateOneCustomerAndOneSubscription()
    {
        using var api = new SubscriptionApi();
        api.Maxio.SubscriptionDelay = TimeSpan.FromMilliseconds(500);
        var shopper = await api.NewShopperAsync();

        var responses = await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => shopper.SubscribeAsync()));

        Assert.AreEqual(1, api.Maxio.Posts("customers"));
        Assert.AreEqual(1, api.Maxio.Posts("subscriptions"));
        Assert.AreEqual(1, responses.Count(r => r.StatusCode == HttpStatusCode.Created));
        var statuses = string.Join(",", responses.Select(r => (int)r.StatusCode));
        foreach (var r in responses.Where(r => (int)r.StatusCode == 500)) statuses += " " + await r.Content.ReadAsStringAsync();
        Assert.IsTrue(responses.All(r => r.StatusCode is HttpStatusCode.Created or HttpStatusCode.OK or HttpStatusCode.Conflict),
            statuses);
    }

    [TestMethod]
    public async Task ASecondPlanIsASecondSubscriptionForTheSameCustomer()
    {
        using var api = new SubscriptionApi();
        var shopper = await api.NewShopperAsync();

        await shopper.SubscribeAsync("test-pro");
        var basic = await shopper.SubscribeAsync("test-basic");

        Assert.AreEqual(HttpStatusCode.Created, basic.StatusCode);
        Assert.AreEqual(1, api.Maxio.Posts("customers"));
        Assert.AreEqual(2, (await shopper.SubscriptionsAsync()).Count);
    }

    [TestMethod]
    public async Task ACanceledSubscriptionCanBeReplaced()
    {
        using var api = new SubscriptionApi();
        var shopper = await api.NewShopperAsync();
        await shopper.SubscribeAsync();
        api.Maxio.SetState("canceled");

        var again = await shopper.SubscribeAsync();

        Assert.AreEqual(HttpStatusCode.Created, again.StatusCode);
        Assert.AreEqual(2, api.Maxio.Posts("subscriptions"));
    }

    [TestMethod]
    [DataRow("{\"planHandle\":\"nope\"}")]
    [DataRow("{}")]
    [DataRow("not json")]
    public async Task RejectsABadRequestWithoutWriting(string json)
    {
        using var api = new SubscriptionApi();
        var shopper = await api.NewShopperAsync();

        var response = await shopper.Client.PostAsync("api/subscriptions", new StringContent(json, Encoding.UTF8, "application/json"));

        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.AreEqual(0, api.Maxio.Posts("customers") + api.Maxio.Posts("subscriptions"));
    }

    [TestMethod]
    public async Task ARejectionIsReportedAndDoesNotBlockARetry()
    {
        using var api = new SubscriptionApi();
        var shopper = await api.NewShopperAsync();
        api.Maxio.SubscriptionFault = Fault.Rejected;

        var rejected = await shopper.SubscribeAsync();
        api.Maxio.SubscriptionFault = Fault.None;
        var retried = await shopper.SubscribeAsync();

        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, rejected.StatusCode);
        StringAssert.Contains(await rejected.Content.ReadAsStringAsync(), "Not allowed here.");
        Assert.AreEqual(HttpStatusCode.Created, retried.StatusCode);
    }

    [TestMethod]
    public async Task ALostCustomerResponseIsSettledByReference()
    {
        using var api = new SubscriptionApi();
        var shopper = await api.NewShopperAsync();
        api.Maxio.CustomerFault = Fault.DropAfterApplying;

        var response = await shopper.SubscribeAsync();

        Assert.AreEqual(HttpStatusCode.Created, response.StatusCode);
        Assert.AreEqual(1, api.Maxio.Posts("customers"));
    }

    [TestMethod]
    public async Task ALostSubscriptionResponseIsSettledByReference()
    {
        using var api = new SubscriptionApi();
        var shopper = await api.NewShopperAsync();
        api.Maxio.SubscriptionFault = Fault.DropAfterApplying;

        var response = await shopper.SubscribeAsync();

        Assert.AreEqual(HttpStatusCode.Created, response.StatusCode);
        Assert.AreEqual(1, api.Maxio.Posts("subscriptions"));
    }

    [TestMethod]
    public async Task AnUnsettledWriteIsNotResentUntilTheSettleWindowHasPassed()
    {
        using var api = new SubscriptionApi();
        var shopper = await api.NewShopperAsync();
        api.Maxio.SubscriptionFault = Fault.DropBeforeApplying;

        var lost = await shopper.SubscribeAsync();
        api.Maxio.SubscriptionFault = Fault.None;
        var tooSoon = await shopper.SubscribeAsync();

        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, lost.StatusCode);
        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, tooSoon.StatusCode);
        Assert.AreEqual(1, api.Maxio.Posts("subscriptions"));

        await api.AgeSubscriptionClaimAsync(shopper, "test-pro");
        var later = await shopper.SubscribeAsync();

        Assert.AreEqual(HttpStatusCode.Created, later.StatusCode);
        Assert.AreEqual(2, api.Maxio.Posts("subscriptions"));
    }

    [TestMethod]
    public async Task AWriteAnsweredWithAServerErrorIsSentOnce()
    {
        using var api = new SubscriptionApi();
        var shopper = await api.NewShopperAsync();
        api.Maxio.SubscriptionFault = Fault.ServiceUnavailable;

        var response = await shopper.SubscribeAsync();

        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.AreEqual(1, api.Maxio.Posts("subscriptions"));
    }

    [TestMethod]
    public async Task OurCredentialFailureIsNotBlamedOnTheCaller()
    {
        using var api = new SubscriptionApi();
        var shopper = await api.NewShopperAsync();
        api.Maxio.ReadFault = Fault.Unauthorized;

        var response = await shopper.Client.GetAsync("api/subscription-plans");

        Assert.AreEqual(HttpStatusCode.BadGateway, response.StatusCode);
        var message = await response.Content.ReadAsStringAsync();
        StringAssert.Contains(message, "currently unavailable");
        Assert.IsFalse(message.Contains("maxio.test"));
    }
}
