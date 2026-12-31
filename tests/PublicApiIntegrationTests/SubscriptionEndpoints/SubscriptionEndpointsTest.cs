using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.eShopWeb.Infrastructure.Billing.Maxio;
using Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class SubscriptionEndpointsTest
{
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    private FakeMaxio _maxio = null!;
    private WebApplicationFactory<Program> _application = null!;

    [TestInitialize]
    public void Initialize()
    {
        _maxio = new FakeMaxio();
        _application = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            builder.ConfigureTestServices(services =>
            {
                // Overrides whatever user-secrets or the environment hold on this machine.
                services.PostConfigure<MaxioOptions>(options =>
                {
                    options.ApiKey = "test-key";
                    options.Subdomain = "test";
                    options.ProductFamilyHandle = "test-plans";
                    options.BaseUrl = "http://maxio.test/";
                });
                services.AddHttpClient("ISubscriptionBillingGateway").ConfigurePrimaryHttpMessageHandler(() => _maxio);
            }));
    }

    [TestCleanup]
    public void Cleanup() => _application.Dispose();

    [TestMethod]
    [DataRow("GET", "api/subscription-plans")]
    [DataRow("GET", "api/my-subscriptions")]
    [DataRow("POST", "api/subscriptions")]
    public async Task RequiresAToken(string method, string path)
    {
        var request = new HttpRequestMessage(new HttpMethod(method), path);
        if (method == "POST") request.Content = JsonContent.Create(new { planHandle = "plan-pro" });

        var response = await _application.CreateClient().SendAsync(request);

        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    public async Task ListsPlansCheapestFirst()
    {
        var response = await Client().GetFromJsonAsync<ListSubscriptionPlansResponse>("api/subscription-plans", Web);

        CollectionAssert.AreEqual(new[] { "plan-basic", "plan-pro" }, response!.Plans.Select(p => p.Handle).ToArray());
        Assert.AreEqual(299m, response.Plans[1].Price);
    }

    [TestMethod]
    public async Task SubscribesOnceAndShowsItInMySubscriptions()
    {
        var client = Client();

        var first = await client.PostAsJsonAsync("api/subscriptions", new { planHandle = "plan-pro" });
        var second = await client.PostAsJsonAsync("api/subscriptions", new { planHandle = "plan-pro" });
        var mine = await client.GetFromJsonAsync<ListMySubscriptionsResponse>("api/my-subscriptions", Web);

        Assert.AreEqual(HttpStatusCode.Created, first.StatusCode);
        var created = (await first.Content.ReadFromJsonAsync<CreateSubscriptionResponse>(Web))!;
        Assert.AreEqual("plan-pro", created.Subscription.PlanHandle);
        Assert.AreEqual(299m, created.Subscription.Price);
        Assert.AreEqual("active", created.Subscription.State);
        Assert.AreEqual(DateTimeOffset.Parse("2030-02-01T00:00:00+00:00"), created.Subscription.NextBillingDate);
        Assert.IsFalse(created.AlreadySubscribed);

        Assert.AreEqual(HttpStatusCode.OK, second.StatusCode);
        Assert.IsTrue((await second.Content.ReadFromJsonAsync<CreateSubscriptionResponse>(Web))!.AlreadySubscribed);

        Assert.AreEqual(created.Subscription.Id, mine!.Subscriptions.Single().Id);
    }

    [TestMethod]
    public async Task DoubleClickCreatesOneCustomerAndOneSubscription()
    {
        var client = Client();

        var responses = await Task.WhenAll(Enumerable.Range(0, 5)
            .Select(_ => client.PostAsJsonAsync("api/subscriptions", new { planHandle = "plan-pro" })));

        Assert.AreEqual(1, responses.Count(r => r.StatusCode == HttpStatusCode.Created));
        Assert.AreEqual(4, responses.Count(r => r.StatusCode == HttpStatusCode.OK));
        Assert.AreEqual(1, _maxio.CustomerCount);
        Assert.AreEqual(1, _maxio.SubscriptionCount);
    }

    [TestMethod]
    public async Task DoesNotShowOneUsersSubscriptionsToAnother()
    {
        await Client().PostAsJsonAsync("api/subscriptions", new { planHandle = "plan-pro" });

        var others = await Client(ApiTokenHelper.GetAdminUserToken())
            .GetFromJsonAsync<ListMySubscriptionsResponse>("api/my-subscriptions", Web);

        Assert.AreEqual(0, others!.Subscriptions.Count);
    }

    [TestMethod]
    public async Task ValidatesThePlan()
    {
        var client = Client();

        var missing = await client.PostAsJsonAsync("api/subscriptions", new { });
        var unknown = await client.PostAsJsonAsync("api/subscriptions", new { planHandle = "nope" });

        Assert.AreEqual(HttpStatusCode.BadRequest, missing.StatusCode);
        Assert.AreEqual(HttpStatusCode.NotFound, unknown.StatusCode);
        Assert.AreEqual(0, _maxio.CustomerCount);
    }

    [TestMethod]
    public async Task AnswersServiceUnavailableWhenMaxioIsDown()
    {
        _maxio.Outage = HttpStatusCode.InternalServerError;

        var response = await Client().PostAsJsonAsync("api/subscriptions", new { planHandle = "plan-pro" });

        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, response.StatusCode);
    }

    private HttpClient Client(string? token = null)
    {
        var client = _application.CreateClient();
        client.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", token ?? ApiTokenHelper.GetNormalUserToken());
        return client;
    }
}
