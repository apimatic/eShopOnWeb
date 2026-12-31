using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.eShopWeb.Infrastructure.Billing.Maxio;
using Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class SubscriptionEndpointsTest
{
    private readonly FakeMaxio _maxio = new();
    private WebApplicationFactory<Program> _application = null!;

    [TestInitialize]
    public void Initialize() => _application = CreateApplication(FakeMaxio.ApiKey);

    [TestCleanup]
    public void Cleanup() => _application.Dispose();

    [DataTestMethod]
    [DataRow("GET", "api/subscription-plans")]
    [DataRow("GET", "api/my-subscriptions")]
    [DataRow("POST", "api/subscriptions")]
    public async Task ReturnsUnauthorizedWithoutToken(string method, string url)
    {
        var request = new HttpRequestMessage(new HttpMethod(method), url);
        if (method == "POST")
        {
            request.Content = JsonContent.Create(new { planHandle = "gold" });
        }

        var response = await AnonymousClient().SendAsync(request);

        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.AreEqual(0, _maxio.Requests.Count);
    }

    [TestMethod]
    public async Task ListsPlansOfConfiguredFamily()
    {
        var plans = await ListPlansAsync();

        CollectionAssert.AreEqual(new[] { "card-only", "silver", "gold" }, plans.Select(p => p.Handle).ToArray());
        Assert.AreEqual("Silver Plan", plans[1].Name);
        Assert.AreEqual(29.50m, plans[1].Price);
        Assert.AreEqual("EUR", plans[1].Currency);
        Assert.AreEqual(1, plans[1].BillingInterval);
        Assert.AreEqual("month", plans[1].BillingIntervalUnit);
        Assert.IsTrue(plans[0].RequiresPaymentMethod);
    }

    [TestMethod]
    public async Task ListsPlansWithoutCurrencyWhenSiteCannotBeRead()
    {
        _maxio.Intercept = call => call == "GET site.json" ? FakeMaxio.Respond(HttpStatusCode.Forbidden) : null;

        var plans = await ListPlansAsync();

        Assert.AreEqual(3, plans.Count);
        Assert.IsNull(plans[0].Currency);
    }

    [TestMethod]
    public async Task SubscribesAndShowsSubscriptionInAccount()
    {
        Assert.AreEqual(0, (await ListMineAsync()).Count);

        var response = await SubscribeAsync("gold");

        Assert.AreEqual(HttpStatusCode.Created, response.StatusCode);
        var subscription = await ReadSubscriptionAsync(response);
        Assert.AreEqual("gold", subscription.PlanHandle);
        Assert.AreEqual("Gold Plan", subscription.PlanName);
        Assert.AreEqual(299m, subscription.Price);
        Assert.AreEqual("EUR", subscription.Currency);
        Assert.AreEqual("active", subscription.State);
        Assert.AreEqual(DateTimeOffset.Parse("2030-02-01T10:00:00+05:00"), subscription.NextBillingDate);
        Assert.AreEqual("demouser@microsoft.com", (string?)_maxio.Customers.Single()["email"]);
        Assert.AreEqual("remittance", (string?)_maxio.Subscriptions.Single()["payment_collection_method"]);

        var mine = await ListMineAsync();
        Assert.AreEqual(subscription.Id, mine.Single().Id);
        Assert.AreEqual(0, (await ListMineAsync(ApiTokenHelper.GetAdminUserToken())).Count);
    }

    [TestMethod]
    public async Task ConcurrentRequestsCreateOneCustomerAndOneSubscription()
    {
        var responses = await Task.WhenAll(Enumerable.Range(0, 10).Select(_ => SubscribeAsync("gold")));

        Assert.AreEqual(1, responses.Count(r => r.StatusCode == HttpStatusCode.Created));
        Assert.AreEqual(9, responses.Count(r => r.StatusCode == HttpStatusCode.OK));
        Assert.AreEqual(1, (await Task.WhenAll(responses.Select(ReadSubscriptionAsync))).Select(s => s.Id).Distinct().Count());
        Assert.AreEqual(1, _maxio.Customers.Count);
        Assert.AreEqual(1, _maxio.Subscriptions.Count);
    }

    [TestMethod]
    public async Task RepeatedRequestReturnsExistingSubscriptionEvenWhenPastDue()
    {
        await SubscribeAsync("gold");
        _maxio.Subscriptions.Single()["state"] = "past_due";

        var response = await SubscribeAsync("GOLD");

        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        Assert.AreEqual("past_due", (await ReadSubscriptionAsync(response)).State);
        Assert.AreEqual(1, _maxio.Subscriptions.Count);
    }

    [TestMethod]
    public async Task WaitsForConcurrentSignupToFinish()
    {
        await SubscribeAsync("gold");
        var subscription = _maxio.Subscriptions.Single();
        subscription["state"] = "pending";
        _maxio.InterceptAfter = call =>
        {
            if (call == $"GET subscriptions/{subscription["id"]}.json")
            {
                subscription["state"] = "active";
            }
            return null;
        };

        var response = await SubscribeAsync("gold");

        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        var result = await ReadSubscriptionAsync(response);
        Assert.AreEqual("active", result.State);
        Assert.IsNotNull(result.NextBillingDate);
        Assert.AreEqual(1, _maxio.Subscriptions.Count);
    }

    [TestMethod]
    public async Task CanSubscribeAgainAfterCancellation()
    {
        await SubscribeAsync("gold");
        _maxio.Subscriptions.Single()["state"] = "canceled";

        var response = await SubscribeAsync("gold");

        Assert.AreEqual(HttpStatusCode.Created, response.StatusCode);
        var mine = await ListMineAsync();
        CollectionAssert.AreEqual(new[] { "active", "canceled" }, mine.Select(s => s.State).ToArray());
        Assert.IsNotNull(mine[0].NextBillingDate);
        Assert.IsNull(mine[1].NextBillingDate);
    }

    [TestMethod]
    public async Task CanSubscribeAgainAfterSubscriptionWasMovedToAnotherPlan()
    {
        await SubscribeAsync("gold");
        _maxio.Subscriptions.Single()["product"] = _maxio.Products.Single(p => (string?)p["handle"] == "silver").DeepClone();

        var response = await SubscribeAsync("gold");

        Assert.AreEqual(HttpStatusCode.Created, response.StatusCode);
        Assert.AreEqual("gold", (await ReadSubscriptionAsync(response)).PlanHandle);
    }

    [TestMethod]
    public async Task RecoversWhenResponsesToWritesAreLost()
    {
        _maxio.InterceptAfter = call => call.StartsWith("POST") ? throw new HttpRequestException("connection reset") : null;

        var response = await SubscribeAsync("gold");

        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        Assert.AreEqual(1, _maxio.Customers.Count);
        Assert.AreEqual(1, _maxio.Subscriptions.Count);
    }

    [TestMethod]
    public async Task RetriesFailedReadsButNotFailedWrites()
    {
        var failed = new HashSet<string>();
        _maxio.Intercept = call => failed.Add(call) ? FakeMaxio.Respond(HttpStatusCode.BadGateway) : null;

        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, (await SubscribeAsync("gold")).StatusCode);
        Assert.AreEqual(1, _maxio.Requests.Count(r => r == "POST customers.json"));
        Assert.AreEqual(0, _maxio.Customers.Count);
    }

    [DataTestMethod]
    [DataRow("{\"planHandle\":\"gold")]
    [DataRow("{\"planHandle\":\" \"}")]
    [DataRow("{}")]
    [DataRow("")]
    public async Task ReturnsBadRequestForUnusableBody(string body)
    {
        var response = await Client().PostAsync("api/subscriptions", new StringContent(body, Encoding.UTF8, "application/json"));

        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.AreEqual(0, _maxio.Requests.Count);
    }

    [TestMethod]
    public async Task ReturnsNotFoundForUnknownPlan()
    {
        var response = await SubscribeAsync("platinum");

        Assert.AreEqual(HttpStatusCode.NotFound, response.StatusCode);
        Assert.AreEqual(0, _maxio.Customers.Count);
    }

    [TestMethod]
    public async Task RejectsPlanThatRequiresPaymentMethod()
    {
        var response = await SubscribeAsync("card-only");

        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        Assert.AreEqual(0, _maxio.Customers.Count);
    }

    [TestMethod]
    public async Task PassesOnValidationErrors()
    {
        _maxio.Intercept = call => call == "POST subscriptions.json"
            ? FakeMaxio.Respond(HttpStatusCode.UnprocessableEntity, """{"errors":{"product":["cannot be sold"]}}""")
            : null;

        var response = await SubscribeAsync("gold");

        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        StringAssert.Contains(await response.Content.ReadAsStringAsync(), "product: cannot be sold");
    }

    [DataTestMethod]
    [DataRow("")]
    [DataRow("wrong-key")]
    public async Task ReturnsServiceUnavailableWithoutDetailsWhenMisconfigured(string apiKey)
    {
        using var application = CreateApplication(apiKey);

        var response = await Client(application).GetAsync("api/subscription-plans");

        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        var body = await response.Content.ReadAsStringAsync();
        Assert.IsFalse(body.Contains("Maxio"), body);
    }

    [TestMethod]
    public void DerivesBaseAddressFromSubdomainUnlessOverridden()
    {
        Assert.AreEqual("https://acme.chargify.com/", new MaxioOptions { Subdomain = "acme" }.GetBaseAddress().AbsoluteUri);
        Assert.AreEqual("http://localhost:1234/api/", new MaxioOptions { Subdomain = "acme", BaseUrl = "http://localhost:1234/api" }.GetBaseAddress().AbsoluteUri);
        Assert.IsNotNull(new MaxioOptions { ApiKey = "k", ProductFamilyHandle = "f", Subdomain = "evil.test/" }.FindProblem());
    }

    private WebApplicationFactory<Program> CreateApplication(string apiKey) =>
        new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            // Added last, so these win over any real settings in the developer's user secrets or environment.
            builder.ConfigureAppConfiguration((_, configuration) => configuration.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Maxio:ApiKey"] = apiKey,
                ["Maxio:Subdomain"] = "",
                ["Maxio:ProductFamilyHandle"] = FakeMaxio.FamilyHandle,
                ["Maxio:BaseUrl"] = FakeMaxio.BaseUrl
            }));
            builder.ConfigureTestServices(services =>
                services.AddHttpClient<MaxioClient>().ConfigurePrimaryHttpMessageHandler(() => _maxio));
        });

    // HTTPS from the start, because following the redirect to it would drop the Authorization header.
    private HttpClient AnonymousClient(WebApplicationFactory<Program>? application = null) =>
        (application ?? _application).CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });

    private HttpClient Client(WebApplicationFactory<Program>? application = null, string? token = null)
    {
        var client = AnonymousClient(application);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token ?? ApiTokenHelper.GetNormalUserToken());
        return client;
    }

    private Task<HttpResponseMessage> SubscribeAsync(string planHandle) =>
        Client().PostAsJsonAsync("api/subscriptions", new { planHandle });

    private static async Task<SubscriptionDto> ReadSubscriptionAsync(HttpResponseMessage response) =>
        (await response.Content.ReadFromJsonAsync<CreateSubscriptionResponse>())!.Subscription;

    private async Task<List<SubscriptionPlanDto>> ListPlansAsync() =>
        (await Client().GetFromJsonAsync<ListSubscriptionPlansResponse>("api/subscription-plans"))!.SubscriptionPlans;

    private async Task<List<SubscriptionDto>> ListMineAsync(string? token = null) =>
        (await Client(token: token).GetFromJsonAsync<ListMySubscriptionsResponse>("api/my-subscriptions"))!.Subscriptions;
}
