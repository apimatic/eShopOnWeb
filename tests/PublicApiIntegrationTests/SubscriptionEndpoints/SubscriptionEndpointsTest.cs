using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.eShopWeb;
using Microsoft.eShopWeb.Infrastructure.Billing.Maxio;
using Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Threading.Tasks;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class SubscriptionEndpointsTest
{
    private readonly FakeMaxio _maxio = new();
    private WebApplicationFactory<Program> _application = null!;
    private string _apiKey = "test-key";

    [TestInitialize]
    public void Initialize()
    {
        _application = new WebApplicationFactory<Program>().WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
        {
            // Applied last, so that a developer's own user-secrets never make the tests talk to a real site.
            services.PostConfigure<MaxioOptions>(options =>
            {
                options.ApiKey = _apiKey;
                options.Subdomain = "test";
                options.ProductFamilyHandle = "test-family";
                options.BaseUrl = null;
            });
            services.AddHttpClient(MaxioServiceCollectionExtensions.HTTP_CLIENT_NAME).ConfigurePrimaryHttpMessageHandler(() => _maxio);
        }));
    }

    [TestCleanup]
    public void Cleanup() => _application.Dispose();

    [TestMethod]
    [DataRow("GET", "api/subscription-plans")]
    [DataRow("GET", "api/my-subscriptions")]
    [DataRow("POST", "api/subscriptions")]
    public async Task RequiresAuthentication(string method, string path)
    {
        var request = new HttpRequestMessage(new HttpMethod(method), path);
        if (method == "POST") request.Content = PlanJson("pro");

        var response = await CreateClient().SendAsync(request);

        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    public async Task ListsPlans()
    {
        var response = await NewClient().GetAsync("api/subscription-plans");
        response.EnsureSuccessStatusCode();
        var plans = (await response.Content.ReadAsStringAsync()).FromJson<ListSubscriptionPlansResponse>()!.SubscriptionPlans;

        CollectionAssert.AreEqual(new[] { "card-only", "basic", "pro" }, plans.Select(p => p.Handle).ToArray());
        Assert.AreEqual(299m, plans[2].Price);
        Assert.AreEqual("USD", plans[2].Currency);
        Assert.IsTrue(plans[0].RequiresPaymentMethod);
    }

    [TestMethod]
    public async Task SubscribesAndListsSubscription()
    {
        var client = NewClient();
        var response = await client.PostAsync("api/subscriptions", PlanJson("pro"));
        Assert.AreEqual(HttpStatusCode.Created, response.StatusCode);
        var created = (await response.Content.ReadAsStringAsync()).FromJson<CreateSubscriptionResponse>()!.Subscription;

        Assert.AreEqual("pro", created.PlanHandle);
        Assert.AreEqual(299m, created.Price);
        Assert.AreEqual("active", created.State);
        Assert.AreEqual(new DateTimeOffset(2027, 1, 31, 8, 57, 33, TimeSpan.Zero), created.NextBillingDate);

        var list = (await client.GetStringAsync("api/my-subscriptions")).FromJson<ListMySubscriptionsResponse>()!.Subscriptions;
        Assert.AreEqual(created.Id, list.Single().Id);

        // Another shopper does not see it.
        var others = (await NewClient(ApiTokenHelper.GetAdminUserToken()).GetStringAsync("api/my-subscriptions")).FromJson<ListMySubscriptionsResponse>()!;
        Assert.AreEqual(0, others.Subscriptions.Count);
    }

    [TestMethod]
    public async Task ConcurrentRequestsCreateOneCustomerAndSubscription()
    {
        var client = NewClient();
        var responses = await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => client.PostAsync("api/subscriptions", PlanJson("pro"))));

        Assert.AreEqual(1, responses.Count(r => r.StatusCode == HttpStatusCode.Created));
        Assert.AreEqual(4, responses.Count(r => r.StatusCode == HttpStatusCode.OK));
        Assert.AreEqual(1, _maxio.Customers.Count);
        Assert.AreEqual(1, _maxio.Subscriptions.Count);
    }

    [TestMethod]
    public async Task CanSubscribeAgainAfterCancellation()
    {
        var client = NewClient();
        await client.PostAsync("api/subscriptions", PlanJson("pro"));
        _maxio.Subscriptions[0]["state"] = "canceled";

        var response = await client.PostAsync("api/subscriptions", PlanJson("pro"));

        Assert.AreEqual(HttpStatusCode.Created, response.StatusCode);
        Assert.AreEqual(2, _maxio.Subscriptions.Count);
    }

    [TestMethod]
    [DataRow("""{"planHandle":"nope"}""", HttpStatusCode.NotFound)]
    [DataRow("""{"planHandle":"card-only"}""", HttpStatusCode.UnprocessableEntity)]
    [DataRow("""{"planHandle":" "}""", HttpStatusCode.BadRequest)]
    [DataRow("{}", HttpStatusCode.BadRequest)]
    [DataRow("{oops", HttpStatusCode.BadRequest)]
    public async Task RejectsInvalidRequests(string json, HttpStatusCode expected)
    {
        var response = await NewClient().PostAsync("api/subscriptions", new StringContent(json, Encoding.UTF8, "application/json"));

        Assert.AreEqual(expected, response.StatusCode);
        Assert.AreEqual(0, _maxio.Customers.Count);
    }

    [TestMethod]
    public async Task ReportsUnavailableBillingSystem()
    {
        _maxio.IsDown = true;
        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, (await NewClient().GetAsync("api/my-subscriptions")).StatusCode);
    }

    [TestMethod]
    public async Task ReportsMissingConfiguration()
    {
        _apiKey = "";
        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, (await NewClient().GetAsync("api/subscription-plans")).StatusCode);
    }

    private HttpClient NewClient(string? token = null)
    {
        var client = CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token ?? ApiTokenHelper.GetNormalUserToken());
        return client;
    }

    // With an HTTP address, HTTPS redirection would make the client drop the token if an HTTPS port is configured.
    private HttpClient CreateClient()
        => _application.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });

    private static StringContent PlanJson(string handle)
        => new($$"""{"planHandle":"{{handle}}"}""", Encoding.UTF8, "application/json");
}
