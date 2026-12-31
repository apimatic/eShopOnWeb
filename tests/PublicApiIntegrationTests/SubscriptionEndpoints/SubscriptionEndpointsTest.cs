using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text;
using System.Threading.Tasks;
using Microsoft.eShopWeb.Infrastructure.Billing;
using Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class SubscriptionEndpointsTest
{
    private readonly FakeMaxio _maxio = new();
    private readonly List<SubscriptionApplication> _applications = new();

    [TestCleanup]
    public void Cleanup() => _applications.ForEach(application => application.Dispose());

    [TestMethod]
    [DataRow("GET", "api/subscription-plans")]
    [DataRow("GET", "api/my-subscriptions")]
    [DataRow("POST", "api/subscriptions")]
    public async Task RequiresToken(string method, string path)
    {
        var client = StartApplication().CreateClient(token: null);

        var response = await client.SendAsync(new HttpRequestMessage(new HttpMethod(method), path)
        {
            Content = method == "POST" ? JsonContent.Create(new { planHandle = "pro" }) : null
        });

        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.AreEqual(0, _maxio.Requests.Count);
    }

    [TestMethod]
    public async Task ListsPlansFromConfiguredFamilyCheapestFirst()
    {
        _maxio.Products[0]["initial_charge_in_cents"] = 500;
        _maxio.AddProduct("retired", 100)["archived_at"] = "2020-01-01T00:00:00Z";
        _maxio.AddProduct(handle: null, 100);

        var plans = await ListPlansAsync(StartUserClient());

        CollectionAssert.AreEqual(new[] { "basic", "pro" }, plans.Select(plan => plan.Handle).ToArray());
        Assert.AreEqual(29.50m, plans[0].Price);
        Assert.AreEqual("EUR", plans[0].Currency);
        Assert.AreEqual(1, plans[0].Interval);
        Assert.AreEqual("month", plans[0].IntervalUnit);
        Assert.IsNull(plans[0].SetupFee);
        Assert.AreEqual(5m, plans[1].SetupFee);
    }

    [TestMethod]
    public async Task ListsPlansBeyondTheFirstPage()
    {
        for (var i = 0; i < 250; i++)
        {
            _maxio.AddProduct($"plan-{i}", 100_000 + i);
        }

        var plans = await ListPlansAsync(StartUserClient());

        Assert.AreEqual(252, plans.Count);
    }

    [TestMethod]
    public async Task ListsPlansWithoutCurrencyWhenSiteCannotBeRead()
    {
        _maxio.Intercept = request => request.RequestUri!.AbsolutePath == "/site.json"
            ? new HttpResponseMessage(HttpStatusCode.Forbidden) : null;

        var plans = await ListPlansAsync(StartUserClient());

        Assert.AreEqual(2, plans.Count);
        Assert.IsNull(plans[0].Currency);
    }

    [TestMethod]
    public async Task SubscribesAndShowsSubscriptionInAccount()
    {
        var client = StartUserClient();
        Assert.AreEqual(0, (await ListMineAsync(client)).Count);

        var response = await SubscribeAsync(client, "pro");
        var created = await ReadSubscriptionAsync(response);

        Assert.AreEqual(HttpStatusCode.Created, response.StatusCode);
        Assert.AreEqual("active", created.State);
        Assert.AreEqual("pro", created.PlanHandle);
        Assert.AreEqual("pro plan", created.PlanName);
        Assert.AreEqual(299m, created.Price);
        Assert.AreEqual("EUR", created.Currency);
        Assert.AreEqual(DateTimeOffset.Parse("2030-02-01T10:00:00+05:00"), created.NextBillingDate);

        var mine = await ListMineAsync(client);
        Assert.AreEqual(created.Id, mine.Single().Id);

        Assert.AreEqual("demouser@microsoft.com", _maxio.Customers.Single()["email"]!.ToString());
        Assert.AreEqual("remittance", _maxio.CreateSubscriptionBodies.Single()["payment_collection_method"]!.ToString());
    }

    [TestMethod]
    public async Task OnlyShowsCallersOwnSubscriptions()
    {
        var application = StartApplication();
        await SubscribeAsync(application.CreateClient(ApiTokenHelper.GetNormalUserToken()), "pro");

        var others = await ListMineAsync(application.CreateClient(ApiTokenHelper.GetAdminUserToken()));

        Assert.AreEqual(0, others.Count);
    }

    [TestMethod]
    public async Task ConcurrentRequestsCreateOneCustomerAndSubscription()
    {
        var client = StartUserClient();

        var responses = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => SubscribeAsync(client, "pro")));

        await AssertSingleEnrollmentAsync(responses);
        Assert.AreEqual(1, _maxio.CountRequests(HttpMethod.Post, "/subscriptions.json"));
    }

    [TestMethod]
    [DataRow("/customers.json")]
    [DataRow("/subscriptions.json")]
    public async Task InstanceThatLosesCreateRaceReturnsWinnersSubscription(string contestedPath)
    {
        // Another request, unseen by the app, creates the same record just before the app does.
        using var competitor = new HttpClient(_maxio, disposeHandler: false);
        _maxio.Intercept = request =>
        {
            if (request.Method == HttpMethod.Post && request.RequestUri!.AbsolutePath == contestedPath)
            {
                _maxio.Intercept = null;
                using var copy = new HttpRequestMessage(HttpMethod.Post, request.RequestUri)
                {
                    Content = new StringContent(request.Content!.ReadAsStringAsync().Result, Encoding.UTF8, "application/json")
                };
                Assert.AreEqual(HttpStatusCode.Created, competitor.SendAsync(copy).Result.StatusCode);
            }

            return null;
        };

        var response = await SubscribeAsync(StartUserClient(), "pro");

        await AssertSingleEnrollmentAsync(response);
        Assert.AreEqual(2, _maxio.CountRequests(HttpMethod.Post, contestedPath));
    }

    [TestMethod]
    public async Task RecoversWhenResponseToCreateIsLost()
    {
        _maxio.InterceptResponse = request => request.Method == HttpMethod.Post
            ? new HttpResponseMessage(HttpStatusCode.BadGateway) : null;

        var response = await SubscribeAsync(StartUserClient(), "pro");

        await AssertSingleEnrollmentAsync(response);
        Assert.AreEqual(1, _maxio.CountRequests(HttpMethod.Post, "/subscriptions.json"), "Creates must not be blindly retried.");
    }

    [TestMethod]
    public async Task RecognizesSubscriberAfterRestart()
    {
        var first = await SubscribeAsync(StartUserClient(), "pro");
        var second = await SubscribeAsync(StartUserClient(), "PRO");

        Assert.AreEqual(HttpStatusCode.OK, second.StatusCode);
        await AssertSingleEnrollmentAsync(first, second);
    }

    [TestMethod]
    [DataRow("past_due")]
    [DataRow("on_hold")]
    [DataRow("unpaid")]
    public async Task DoesNotSubscribeAgainWhileSubscriptionCanResume(string state)
    {
        var client = StartUserClient();
        await SubscribeAsync(client, "pro");
        _maxio.Subscriptions[0]["state"] = state;

        var response = await SubscribeAsync(client, "pro");

        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        Assert.AreEqual(1, _maxio.Subscriptions.Count);
    }

    [TestMethod]
    public async Task SubscribesAgainAfterCancellation()
    {
        var client = StartUserClient();
        for (var i = 0; i < 3; i++)
        {
            var response = await SubscribeAsync(client, "pro");
            Assert.AreEqual(HttpStatusCode.Created, response.StatusCode);
            _maxio.Subscriptions[i]["state"] = i < 2 ? "canceled" : "active";
        }

        var mine = await ListMineAsync(client);

        Assert.AreEqual(1, _maxio.Customers.Count);
        CollectionAssert.AreEqual(new[] { "active", "canceled", "canceled" }, mine.Select(s => s.State).ToArray());
        Assert.IsNotNull(mine[0].NextBillingDate);
        Assert.IsNull(mine[1].NextBillingDate, "An ended subscription will not be billed again.");
    }

    [TestMethod]
    public async Task SubscribesToSecondPlanWithSameCustomer()
    {
        var client = StartUserClient();
        await SubscribeAsync(client, "pro");

        var response = await SubscribeAsync(client, "basic");

        Assert.AreEqual(HttpStatusCode.Created, response.StatusCode);
        Assert.AreEqual(1, _maxio.Customers.Count);
        Assert.AreEqual(2, (await ListMineAsync(client)).Count);
    }

    [TestMethod]
    public async Task InvoicesOnLegacyInvoicingSites()
    {
        _maxio.RelationshipInvoicing = false;

        await SubscribeAsync(StartUserClient(), "pro");

        Assert.AreEqual("invoice", _maxio.CreateSubscriptionBodies.Single()["payment_collection_method"]!.ToString());
    }

    [TestMethod]
    public async Task ReportsRejectionWhenPlanRequiresPaymentMethod()
    {
        _maxio.Products[0]["require_credit_card"] = true;

        var response = await SubscribeAsync(StartUserClient(), "pro");

        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        StringAssert.Contains(await response.Content.ReadAsStringAsync(), "No payment method was on file");
        Assert.AreEqual(0, _maxio.Subscriptions.Count);
    }

    [TestMethod]
    [DataRow("{\"planHandle\":\"unknown\"}", HttpStatusCode.NotFound)]
    [DataRow("{\"planHandle\":\" \"}", HttpStatusCode.BadRequest)]
    [DataRow("{}", HttpStatusCode.BadRequest)]
    [DataRow("{", HttpStatusCode.BadRequest)]
    public async Task RefusesInvalidPlanWithoutCreatingCustomer(string body, HttpStatusCode expected)
    {
        var response = await StartUserClient().PostAsync("api/subscriptions",
            new StringContent(body, Encoding.UTF8, "application/json"));

        Assert.AreEqual(expected, response.StatusCode);
        Assert.AreEqual(0, _maxio.Customers.Count);
    }

    [TestMethod]
    public async Task RetriesReadsWhenMaxioFailsBriefly()
    {
        var failures = 2;
        _maxio.Intercept = request => request.RequestUri!.AbsolutePath.EndsWith("/products.json") && failures-- > 0
            ? new HttpResponseMessage(HttpStatusCode.ServiceUnavailable) : null;

        Assert.AreEqual(2, (await ListPlansAsync(StartUserClient())).Count);
    }

    [TestMethod]
    public async Task ReportsUnavailableWithoutLeakingDetailsWhenMaxioRefusesCredentials()
    {
        _maxio.Intercept = _ => new HttpResponseMessage(HttpStatusCode.Unauthorized)
        {
            Content = new StringContent("HTTP Basic: Access denied.")
        };

        var response = await StartUserClient().GetAsync("api/subscription-plans");

        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.IsFalse((await response.Content.ReadAsStringAsync()).Contains("denied"));
    }

    [TestMethod]
    [DataRow(null, "https://test-site.chargify.com/")]
    [DataRow("https://billing.example.com", "https://billing.example.com/")]
    [DataRow("http://localhost:9999/", "http://localhost:9999/")]
    public async Task CallsConfiguredSiteWithApiKey(string? baseUrl, string expectedPrefix)
    {
        await ListPlansAsync(StartApplication(settings => settings.BaseUrl = baseUrl)
            .CreateClient(ApiTokenHelper.GetNormalUserToken()));

        foreach (var request in _maxio.Requests)
        {
            StringAssert.StartsWith(request.RequestUri!.AbsoluteUri, expectedPrefix);
            Assert.AreEqual($"Basic {Convert.ToBase64String(Encoding.UTF8.GetBytes("test-key:x"))}",
                request.Headers.Authorization!.ToString());
        }
    }

    [TestMethod]
    public async Task BaseUrlMayContainPathAndReplacesSubdomain()
    {
        var client = StartApplication(settings =>
        {
            settings.Subdomain = null;
            settings.BaseUrl = "https://gateway.example.com/maxio/v1";
        }).CreateClient(ApiTokenHelper.GetNormalUserToken());

        await client.GetAsync("api/subscription-plans");

        StringAssert.StartsWith(_maxio.Requests.First().RequestUri!.AbsoluteUri,
            "https://gateway.example.com/maxio/v1/product_families/handle:");
    }

    [TestMethod]
    public async Task OnlyBillingIsUnavailableWhenNotConfigured()
    {
        var problems = new Action<MaxioSettings>[]
        {
            settings => settings.ApiKey = "",
            settings => settings.Subdomain = "",
            settings => settings.Subdomain = "evil.example/",
            settings => settings.ProductFamilyHandle = "",
            settings => settings.BaseUrl = "not a url"
        };

        foreach (var problem in problems)
        {
            var client = StartApplication(problem).CreateClient(ApiTokenHelper.GetNormalUserToken());

            Assert.AreEqual(HttpStatusCode.ServiceUnavailable, (await client.GetAsync("api/subscription-plans")).StatusCode);
            Assert.AreEqual(HttpStatusCode.OK, (await client.GetAsync("api/catalog-types")).StatusCode);
        }

        Assert.AreEqual(0, _maxio.Requests.Count);
    }

    private SubscriptionApplication StartApplication(Action<MaxioSettings>? configure = null)
    {
        var application = new SubscriptionApplication(_maxio, configure);
        _applications.Add(application);
        return application;
    }

    private HttpClient StartUserClient() => StartApplication().CreateClient(ApiTokenHelper.GetNormalUserToken());

    private static Task<HttpResponseMessage> SubscribeAsync(HttpClient client, string planHandle) =>
        client.PostAsJsonAsync("api/subscriptions", new { planHandle });

    private static async Task<List<SubscriptionPlanDto>> ListPlansAsync(HttpClient client) =>
        (await client.GetFromJsonAsync<ListSubscriptionPlansResponse>("api/subscription-plans"))!.SubscriptionPlans;

    private static async Task<List<SubscriptionDto>> ListMineAsync(HttpClient client) =>
        (await client.GetFromJsonAsync<ListMySubscriptionsResponse>("api/my-subscriptions"))!.Subscriptions;

    private static async Task<SubscriptionDto> ReadSubscriptionAsync(HttpResponseMessage response)
    {
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<CreateSubscriptionResponse>())!.Subscription!;
    }

    private async Task AssertSingleEnrollmentAsync(params HttpResponseMessage[] responses)
    {
        Assert.AreEqual(1, _maxio.Customers.Count);
        var id = _maxio.Subscriptions.Single()["id"]!.GetValue<long>();
        foreach (var response in responses)
        {
            Assert.AreEqual(id, (await ReadSubscriptionAsync(response)).Id);
        }

        Assert.IsTrue(responses.Count(response => response.StatusCode == HttpStatusCode.Created) <= 1);
    }
}
