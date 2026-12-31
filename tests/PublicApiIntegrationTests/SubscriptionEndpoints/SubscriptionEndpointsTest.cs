using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.eShopWeb;
using Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Http;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Threading.Tasks;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class SubscriptionEndpointsTest
{
    private readonly FakeMaxio _maxio = new();
    private WebApplicationFactory<Program> _application = null!;

    [TestInitialize]
    public void Initialize() => _application = CreateApplication("test-key");

    [TestCleanup]
    public void Cleanup() => _application.Dispose();

    // Overrides every setting, so that a developer's own user-secrets are never used, and never calls Maxio.
    private WebApplicationFactory<Program> CreateApplication(string apiKey) => new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
    {
        builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Maxio:ApiKey"] = apiKey,
            ["Maxio:Subdomain"] = "",
            ["Maxio:ProductFamilyHandle"] = "test-family",
            ["Maxio:BaseUrl"] = "https://maxio.test"
        }));
        builder.ConfigureTestServices(services => services.ConfigureAll<HttpClientFactoryOptions>(options =>
            options.HttpMessageHandlerBuilderActions.Add(handlerBuilder => handlerBuilder.PrimaryHandler = _maxio)));
    });

    private static HttpClient CreateClient(WebApplicationFactory<Program> application, string? token)
    {
        var client = application.CreateClient();
        client.DefaultRequestHeaders.Authorization = token is null ? null : new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    private HttpClient CreateClient() => CreateClient(_application, ApiTokenHelper.GetNormalUserToken());

    private static Task<HttpResponseMessage> Subscribe(HttpClient client, string? planHandle) =>
        client.PostAsJsonAsync("api/subscriptions", new { planHandle });

    [TestMethod]
    [DataRow("GET", "api/subscription-plans")]
    [DataRow("GET", "api/my-subscriptions")]
    [DataRow("POST", "api/subscriptions")]
    public async Task ReturnsUnauthorizedWithoutToken(string method, string path)
    {
        var request = new HttpRequestMessage(new HttpMethod(method), path);
        if (method == "POST")
        {
            request.Content = JsonContent.Create(new { planHandle = "pro" });
        }

        var response = await CreateClient(_application, token: null).SendAsync(request);

        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    public async Task ListsPlans()
    {
        var response = await CreateClient().GetAsync("api/subscription-plans");

        response.EnsureSuccessStatusCode();
        var plans = (await response.Content.ReadAsStringAsync()).FromJson<ListSubscriptionPlansResponse>()!.SubscriptionPlans;
        var pro = plans.Single(p => p.Handle == "pro");
        Assert.AreEqual(3, plans.Count);
        Assert.AreEqual(299m, pro.Price);
        Assert.AreEqual("USD", pro.Currency);
        Assert.AreEqual("month", pro.BillingIntervalUnit);
        Assert.IsTrue(plans.Single(p => p.Handle == "card-only").RequiresPaymentMethod);
    }

    [TestMethod]
    public async Task SubscribesAndShowsSubscriptionInAccount()
    {
        var client = CreateClient();

        var response = await Subscribe(client, "pro");

        Assert.AreEqual(HttpStatusCode.Created, response.StatusCode);
        var created = (await response.Content.ReadAsStringAsync()).FromJson<CreateSubscriptionResponse>()!.Subscription;
        Assert.AreEqual("pro", created.PlanHandle);
        Assert.AreEqual(299m, created.Price);
        Assert.AreEqual("active", created.State);
        Assert.AreEqual(DateTimeOffset.Parse("2027-02-01T00:00:00Z"), created.NextBillingDate);
        Assert.AreEqual("demouser@microsoft.com", (string?)_maxio.Customers.Single()["email"]);

        var mine = (await client.GetStringAsync("api/my-subscriptions")).FromJson<ListMySubscriptionsResponse>()!.Subscriptions;
        Assert.AreEqual(created.Id, mine.Single().Id);

        var otherClient = CreateClient(_application, ApiTokenHelper.GetAdminUserToken());
        var others = (await otherClient.GetStringAsync("api/my-subscriptions")).FromJson<ListMySubscriptionsResponse>()!.Subscriptions;
        Assert.AreEqual(0, others.Count);
    }

    [TestMethod]
    public async Task CreatesOnlyOneSubscriptionOnDoubleClick()
    {
        var client = CreateClient();

        var responses = await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => Subscribe(client, "pro")));
        var repeated = await Subscribe(client, "pro");

        Assert.AreEqual(1, responses.Count(r => r.StatusCode == HttpStatusCode.Created));
        Assert.AreEqual(4, responses.Count(r => r.StatusCode == HttpStatusCode.OK));
        Assert.AreEqual(HttpStatusCode.OK, repeated.StatusCode);
        Assert.AreEqual(1, _maxio.Customers.Count);
        Assert.AreEqual(1, _maxio.Subscriptions.Count);
    }

    [TestMethod]
    [DataRow(null, HttpStatusCode.BadRequest)]
    [DataRow(" ", HttpStatusCode.BadRequest)]
    [DataRow("nope", HttpStatusCode.NotFound)]
    [DataRow("card-only", HttpStatusCode.UnprocessableEntity)]
    public async Task RejectsInvalidPlan(string? planHandle, HttpStatusCode expected)
    {
        var response = await Subscribe(CreateClient(), planHandle);

        Assert.AreEqual(expected, response.StatusCode);
        Assert.AreEqual(0, _maxio.Customers.Count);
    }

    [TestMethod]
    public async Task ReturnsBadRequestGivenMalformedBody()
    {
        var response = await CreateClient().PostAsync("api/subscriptions", new StringContent("{oops", Encoding.UTF8, "application/json"));

        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [TestMethod]
    public async Task ReturnsServiceUnavailableWithoutDetailsWhenMaxioIsDown()
    {
        _maxio.IsDown = true;

        var response = await CreateClient().GetAsync("api/my-subscriptions");

        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        StringAssert.DoesNotMatch(await response.Content.ReadAsStringAsync(), new("maxio", System.Text.RegularExpressions.RegexOptions.IgnoreCase));
    }

    [TestMethod]
    public async Task OnlyBillingIsUnavailableWhenNotConfigured()
    {
        using var application = CreateApplication(apiKey: "");
        var client = CreateClient(application, ApiTokenHelper.GetNormalUserToken());

        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, (await client.GetAsync("api/subscription-plans")).StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, (await client.GetAsync("api/catalog-brands")).StatusCode);
    }
}
