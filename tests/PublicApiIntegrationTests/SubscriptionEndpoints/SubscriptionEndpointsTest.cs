using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text;
using System.Threading.Tasks;
using Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class SubscriptionEndpointsTest
{
    private readonly SubscriptionApi _api = new();

    [TestCleanup]
    public void Cleanup() => _api.Dispose();

    [TestMethod]
    [DataRow("GET", "api/subscription-plans")]
    [DataRow("POST", "api/subscriptions")]
    [DataRow("GET", "api/my-subscriptions")]
    public async Task RequiresToken(string method, string path)
    {
        var request = new HttpRequestMessage(new HttpMethod(method), path);
        if (method == "POST")
        {
            request.Content = JsonContent.Create(new { planHandle = "gold" });
        }

        var response = await _api.CreateClient().SendAsync(request);

        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.IsTrue(_api.Maxio.Requests.IsEmpty);
    }

    [TestMethod]
    public async Task RejectsTokenOfUnknownAccount()
    {
        var response = await _api.CreateClientFor(ApiTokenHelper.CreateToken("ghost@example.com", Array.Empty<string>())).GetAsync("api/my-subscriptions");

        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    public async Task ListsPlansCheapestFirst()
    {
        var response = await _api.CreateShopperClient().GetFromJsonAsync<ListSubscriptionPlansResponse>("api/subscription-plans");

        var plan = response!.SubscriptionPlans.First();
        Assert.AreEqual(3, response.SubscriptionPlans.Count);
        Assert.AreEqual("silver", plan.Handle);
        Assert.AreEqual(29.50m, plan.Price);
        Assert.AreEqual("USD", plan.Currency);
        Assert.AreEqual("month", plan.IntervalUnit);
        Assert.IsFalse(plan.RequiresPaymentMethod);
        Assert.IsTrue(response.SubscriptionPlans.Single(p => p.Handle == "card-only").RequiresPaymentMethod);
    }

    [TestMethod]
    public async Task SubscribesAndShowsSubscriptionInAccount()
    {
        var client = _api.CreateShopperClient();
        var before = await client.GetFromJsonAsync<ListMySubscriptionsResponse>("api/my-subscriptions");

        var response = await SubscriptionApi.SubscribeAsync(client, "gold");
        var after = await client.GetFromJsonAsync<ListMySubscriptionsResponse>("api/my-subscriptions");

        Assert.AreEqual(0, before!.Subscriptions.Count);
        Assert.AreEqual(HttpStatusCode.Created, response.StatusCode);
        var created = await ReadSubscriptionAsync(response);
        Assert.AreEqual("gold", created.PlanHandle);
        Assert.AreEqual(299m, created.Price);
        Assert.AreEqual("active", created.State);
        Assert.AreEqual(DateTimeOffset.Parse("2027-01-31T11:25:30Z"), created.NextBillingDate);
        Assert.AreEqual(created.Id, after!.Subscriptions.Single().Id);
        Assert.AreEqual("demouser@microsoft.com", _api.Maxio.Customers.Single()["email"]!.ToString());
    }

    [TestMethod]
    public async Task RepeatedSubscribeReturnsExistingSubscription()
    {
        var client = _api.CreateShopperClient();
        var first = await SubscriptionApi.SubscribeAsync(client, "gold");

        // Same account, but a token issued for a differently-cased login.
        var second = await SubscriptionApi.SubscribeAsync(
            _api.CreateClientFor(ApiTokenHelper.CreateToken("DemoUser@Microsoft.com", Array.Empty<string>())), "gold");

        Assert.AreEqual(HttpStatusCode.OK, second.StatusCode);
        Assert.AreEqual((await ReadSubscriptionAsync(first)).Id, (await ReadSubscriptionAsync(second)).Id);
        AssertSingleSignup();
    }

    [TestMethod]
    public async Task ConcurrentSubscribesCreateOneCustomerAndOneSubscription()
    {
        var client = _api.CreateShopperClient();

        var responses = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => SubscriptionApi.SubscribeAsync(client, "gold")));

        Assert.AreEqual(1, responses.Count(r => r.StatusCode == HttpStatusCode.Created));
        Assert.AreEqual(7, responses.Count(r => r.StatusCode == HttpStatusCode.OK));
        var subscriptions = await Task.WhenAll(responses.Select(ReadSubscriptionAsync));
        Assert.AreEqual(1, subscriptions.Select(s => s.Id).Distinct().Count());
        Assert.IsTrue(subscriptions.All(s => s.State == "active"));
        AssertSingleSignup();
    }

    [TestMethod]
    public async Task SubscriptionsAreSeparatePerPlanAndPerUser()
    {
        var shopper = _api.CreateShopperClient();
        var other = _api.CreateClientFor(ApiTokenHelper.GetAdminUserToken());

        await SubscriptionApi.SubscribeAsync(shopper, "gold");
        var secondPlan = await SubscriptionApi.SubscribeAsync(shopper, "silver");
        var otherUser = await SubscriptionApi.SubscribeAsync(other, "gold");
        var others = await other.GetFromJsonAsync<ListMySubscriptionsResponse>("api/my-subscriptions");

        Assert.AreEqual(HttpStatusCode.Created, secondPlan.StatusCode);
        Assert.AreEqual(HttpStatusCode.Created, otherUser.StatusCode);
        Assert.AreEqual((await ReadSubscriptionAsync(otherUser)).Id, others!.Subscriptions.Single().Id);
        Assert.AreEqual(2, _api.Maxio.Customers.Count);
    }

    [TestMethod]
    public async Task CanSubscribeAgainAfterCancellation()
    {
        var client = _api.CreateShopperClient();
        var first = await ReadSubscriptionAsync(await SubscriptionApi.SubscribeAsync(client, "gold"));
        _api.Maxio.Subscriptions.Single()["state"] = "canceled";

        var response = await SubscriptionApi.SubscribeAsync(client, "gold");
        var mine = await client.GetFromJsonAsync<ListMySubscriptionsResponse>("api/my-subscriptions");

        Assert.AreEqual(HttpStatusCode.Created, response.StatusCode);
        Assert.AreNotEqual(first.Id, (await ReadSubscriptionAsync(response)).Id);
        Assert.IsNull(mine!.Subscriptions.Single(s => s.Id == first.Id).NextBillingDate);
    }

    [TestMethod]
    [DataRow("past_due", false)]
    [DataRow("on_hold", false)]
    [DataRow("expired", true)]
    public async Task OnlyAnEndedSubscriptionCanBeReplaced(string state, bool replaced)
    {
        var client = _api.CreateShopperClient();
        await SubscriptionApi.SubscribeAsync(client, "gold");
        _api.Maxio.Subscriptions.Single()["state"] = state;

        var response = await SubscriptionApi.SubscribeAsync(client, "gold");

        Assert.AreEqual(replaced ? HttpStatusCode.Created : HttpStatusCode.OK, response.StatusCode);
    }

    [TestMethod]
    [DataRow(null, HttpStatusCode.BadRequest)]
    [DataRow(" ", HttpStatusCode.BadRequest)]
    [DataRow("no-such-plan", HttpStatusCode.NotFound)]
    [DataRow("card-only", HttpStatusCode.UnprocessableEntity)]
    public async Task InvalidPlanCreatesNothing(string? planHandle, HttpStatusCode expected)
    {
        var response = await SubscriptionApi.SubscribeAsync(_api.CreateShopperClient(), planHandle);

        Assert.AreEqual(expected, response.StatusCode);
        Assert.AreEqual(0, _api.Maxio.Customers.Count);
    }

    [TestMethod]
    public async Task MalformedBodyIsBadRequest()
    {
        var response = await _api.CreateShopperClient().PostAsync("api/subscriptions", new StringContent("{", Encoding.UTF8, "application/json"));

        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task RecoversWhenSignupResponseIsLost(bool tookEffect)
    {
        var lost = false;
        _api.Maxio.Intercept = (request, handled) =>
        {
            if (request.Method == HttpMethod.Post && request.RequestUri!.AbsolutePath == "/subscriptions.json" && handled == tookEffect && !lost)
            {
                lost = true;
                throw new HttpRequestException("Connection reset");
            }

            return null;
        };

        var response = await SubscriptionApi.SubscribeAsync(_api.CreateShopperClient(), "gold");

        Assert.IsTrue(lost);
        Assert.IsTrue(response.IsSuccessStatusCode);
        Assert.AreEqual("active", (await ReadSubscriptionAsync(response)).State);
        AssertSingleSignup();
    }

    [TestMethod]
    public async Task RejectedSignupDoesNotLeakProviderDetails()
    {
        _api.Maxio.Intercept = (request, _) => request.Method == HttpMethod.Post && request.RequestUri!.AbsolutePath == "/subscriptions.json"
            ? FakeMaxio.Errors(HttpStatusCode.UnprocessableEntity, "internal detail")
            : null;

        var response = await SubscriptionApi.SubscribeAsync(_api.CreateShopperClient(), "gold");

        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        Assert.IsFalse((await response.Content.ReadAsStringAsync()).Contains("internal detail"));
    }

    [TestMethod]
    [DataRow(HttpStatusCode.Unauthorized, 1)]
    [DataRow(HttpStatusCode.TooManyRequests, 1)]
    [DataRow(HttpStatusCode.InternalServerError, 3)]
    public async Task ProviderFailureIsServiceUnavailable(HttpStatusCode statusCode, int expectedCalls)
    {
        _api.Maxio.Intercept = (_, _) => new HttpResponseMessage(statusCode) { Content = new StringContent("<html>secret</html>") };

        var response = await _api.CreateShopperClient().GetAsync("api/my-subscriptions");

        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.IsFalse((await response.Content.ReadAsStringAsync()).Contains("secret"));
        Assert.AreEqual(expectedCalls, _api.Maxio.Requests.Count);
    }

    [TestMethod]
    public async Task RecoversFromTransientReadFailure()
    {
        var failed = false;
        _api.Maxio.Intercept = (_, handled) => handled || failed ? null : FailOnce();
        HttpResponseMessage FailOnce()
        {
            failed = true;
            return new HttpResponseMessage(HttpStatusCode.BadGateway);
        }

        var response = await _api.CreateShopperClient().GetAsync("api/my-subscriptions");

        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
    }

    [TestMethod]
    public async Task UsesInvoiceCollectionOnLegacySites()
    {
        _api.Maxio.RelationshipInvoicing = false;

        var response = await SubscriptionApi.SubscribeAsync(_api.CreateShopperClient(), "gold");

        Assert.AreEqual(HttpStatusCode.Created, response.StatusCode);
    }

    [TestMethod]
    [DataRow("", "https://test-site.chargify.com/")]
    [DataRow("http://billing.test:8080/maxio", "http://billing.test:8080/maxio/")]
    [DataRow("http://billing.test:8080/maxio/", "http://billing.test:8080/maxio/")]
    public async Task UsesConfiguredBaseAddress(string baseUrl, string expectedPrefix)
    {
        _api.Settings["Maxio:BaseUrl"] = baseUrl;

        var response = await _api.CreateShopperClient().GetAsync("api/subscription-plans");

        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        Assert.IsTrue(_api.Maxio.Requests.All(r => r.RequestUri!.AbsoluteUri.StartsWith(expectedPrefix)));
        Assert.AreEqual("Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes("test-key:x")),
            _api.Maxio.Requests.First().Headers.Authorization!.ToString());
    }

    [TestMethod]
    [DataRow("Maxio:ApiKey")]
    [DataRow("Maxio:Subdomain")]
    [DataRow("Maxio:ProductFamilyHandle")]
    public async Task MissingSettingDisablesOnlySubscriptions(string key)
    {
        _api.Settings[key] = "";
        var client = _api.CreateShopperClient();

        var plans = await client.GetAsync("api/subscription-plans");
        var catalog = await client.GetAsync("api/catalog-brands");

        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, plans.StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, catalog.StatusCode);
    }

    private void AssertSingleSignup()
    {
        Assert.AreEqual(1, _api.Maxio.Customers.Count);
        Assert.AreEqual(1, _api.Maxio.Subscriptions.Count);
    }

    private static async Task<SubscriptionDto> ReadSubscriptionAsync(HttpResponseMessage response) =>
        (await response.Content.ReadFromJsonAsync<CreateSubscriptionResponse>())!.Subscription;
}
