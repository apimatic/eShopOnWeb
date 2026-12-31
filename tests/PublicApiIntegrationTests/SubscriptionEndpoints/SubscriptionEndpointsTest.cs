using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;
using Microsoft.eShopWeb.PublicApi.SubscriptionPlanEndpoints;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Http;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class SubscriptionEndpointsTest
{
    private FakeMaxioSite _maxio = null!;
    private WebApplicationFactory<Program> _application = null!;

    [TestInitialize]
    public void Initialize()
    {
        _maxio = new FakeMaxioSite();
        _application = CreateApplication("test-key");
    }

    [TestCleanup]
    public void Cleanup() => _application.Dispose();

    [DataTestMethod]
    [DataRow("GET", "api/subscription-plans")]
    [DataRow("GET", "api/my-subscriptions")]
    [DataRow("POST", "api/subscriptions")]
    public async Task RequiresToken(string method, string path)
    {
        var request = new HttpRequestMessage(new HttpMethod(method), path);
        if (method == "POST")
        {
            request.Content = JsonContent.Create(new { planHandle = "gold" });
        }

        var response = await NewClient(_application).SendAsync(request);

        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    public async Task ListsPlans()
    {
        var response = await UserClient().GetFromJsonAsync<ListSubscriptionPlansResponse>("api/subscription-plans");

        CollectionAssert.AreEqual(new[] { "gold", "silver" }, response!.SubscriptionPlans.Select(p => p.Handle).ToArray());
        Assert.AreEqual(19.99m, response.SubscriptionPlans[0].Price);
        Assert.AreEqual("USD", response.SubscriptionPlans[0].Currency);
    }

    [TestMethod]
    public async Task SubscribesOnceAndShowsSubscriptionInAccount()
    {
        var client = UserClient();

        var first = await client.PostAsJsonAsync("api/subscriptions", new { planHandle = "gold" });
        var second = await client.PostAsJsonAsync("api/subscriptions", new { planHandle = "gold" });

        Assert.AreEqual(HttpStatusCode.Created, first.StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, second.StatusCode);
        var created = (await first.Content.ReadFromJsonAsync<CreateSubscriptionResponse>())!;
        var repeated = (await second.Content.ReadFromJsonAsync<CreateSubscriptionResponse>())!;
        Assert.IsFalse(created.AlreadySubscribed);
        Assert.IsTrue(repeated.AlreadySubscribed);
        Assert.AreEqual(created.Subscription.Id, repeated.Subscription.Id);
        Assert.AreEqual("gold", created.Subscription.PlanHandle);
        Assert.AreEqual(19.99m, created.Subscription.Price);
        Assert.AreEqual("active", created.Subscription.State);
        Assert.AreEqual(new DateTimeOffset(2030, 1, 31, 0, 0, 0, TimeSpan.Zero), created.Subscription.NextBillingDate);

        var mine = await client.GetFromJsonAsync<ListMySubscriptionsResponse>("api/my-subscriptions");
        Assert.AreEqual(created.Subscription.Id, mine!.Subscriptions.Single().Id);

        var others = await UserClient(ApiTokenHelper.GetAdminUserToken()).GetFromJsonAsync<ListMySubscriptionsResponse>("api/my-subscriptions");
        Assert.AreEqual(0, others!.Subscriptions.Count);
    }

    [TestMethod]
    public async Task CreatesOneSubscriptionForConcurrentRequestsToSeparateInstances()
    {
        using var otherInstance = CreateApplication("test-key");
        var clients = new[] { UserClient(), UserClient(application: otherInstance) };

        var responses = await Task.WhenAll(Enumerable.Range(0, 10)
            .Select(i => clients[i % 2].PostAsJsonAsync("api/subscriptions", new { planHandle = "gold" })));

        Assert.IsTrue(responses.All(r => r.IsSuccessStatusCode));
        Assert.AreEqual(1, responses.Count(r => r.StatusCode == HttpStatusCode.Created));
        Assert.AreEqual(1, _maxio.Customers.Count);
        Assert.AreEqual(1, _maxio.Subscriptions.Count);
    }

    [DataTestMethod]
    [DataRow("""{"planHandle":"nope"}""", HttpStatusCode.NotFound)]
    [DataRow("""{}""", HttpStatusCode.BadRequest)]
    [DataRow("""{"planHandle":""", HttpStatusCode.BadRequest)]
    public async Task RejectsInvalidPlan(string body, HttpStatusCode expected)
    {
        var response = await UserClient().PostAsync("api/subscriptions", new StringContent(body, Encoding.UTF8, "application/json"));

        Assert.AreEqual(expected, response.StatusCode);
        Assert.AreEqual(0, _maxio.Customers.Count);
    }

    [TestMethod]
    public async Task ReturnsServiceUnavailableWithoutDetailsWhenMaxioFails()
    {
        _maxio.IsDown = true;

        var response = await UserClient().GetAsync("api/my-subscriptions");

        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.IsFalse((await response.Content.ReadAsStringAsync()).Contains("Maxio"));
    }

    [TestMethod]
    public async Task OnlySubscriptionEndpointsFailWhenNotConfigured()
    {
        using var unconfigured = CreateApplication("");
        var client = UserClient(application: unconfigured);

        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, (await client.GetAsync("api/subscription-plans")).StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, (await client.GetAsync("api/catalog-types")).StatusCode);
    }

    // Uses https because a redirect to it, which depends on the environment's ASPNETCORE_URLS, would drop the token.
    private static HttpClient NewClient(WebApplicationFactory<Program> application)
        => application.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });

    private HttpClient UserClient(string? token = null, WebApplicationFactory<Program>? application = null)
    {
        var client = NewClient(application ?? _application);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token ?? ApiTokenHelper.GetNormalUserToken());
        return client;
    }

    // Overrides all Maxio settings, so that a developer's user secrets never point these tests at a real site.
    private WebApplicationFactory<Program> CreateApplication(string apiKey)
        => new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseSetting("Maxio:ApiKey", apiKey);
            builder.UseSetting("Maxio:BaseUrl", "https://maxio.test");
            builder.UseSetting("Maxio:ProductFamilyHandle", "test-family");
            builder.ConfigureTestServices(services => services.ConfigureAll<HttpClientFactoryOptions>(options =>
                options.HttpMessageHandlerBuilderActions.Add(b => b.PrimaryHandler = _maxio)));
        });
}
