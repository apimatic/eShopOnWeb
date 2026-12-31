using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class SubscriptionEndpointsTest
{
    private const string Password = "Pass@word1";

    private FakeMaxio _maxio = null!;
    private WebApplicationFactory<Program> _application = null!;

    [TestInitialize]
    public void Start()
    {
        _maxio = new FakeMaxio();
        _application = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            builder.ConfigureTestServices(services =>
                services.AddHttpClient(MaxioAdvancedBilling.ServiceCollectionExtensions.HttpClientName)
                    .ConfigurePrimaryHttpMessageHandler(() => _maxio)));
    }

    [TestCleanup]
    public void Stop() => _application.Dispose();

    [DataTestMethod]
    [DataRow("GET", "api/subscription-plans")]
    [DataRow("POST", "api/subscriptions")]
    [DataRow("GET", "api/my-subscriptions")]
    public async Task RequiresAToken(string method, string path)
    {
        var request = new HttpRequestMessage(new HttpMethod(method), path);
        if (method == "POST")
        {
            request.Content = JsonContent.Create(new { planHandle = "eshop-pro" });
        }

        var response = await Anonymous().SendAsync(request);

        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    public async Task ListsPlans()
    {
        var client = await SignedInShopper();

        var plan = (await Read(await client.GetAsync("api/subscription-plans"))).GetProperty("plans")[0];

        Assert.AreEqual("eshop-pro", plan.GetProperty("handle").GetString());
        Assert.AreEqual(299m, plan.GetProperty("price").GetDecimal());
    }

    [TestMethod]
    public async Task SubscribesOnceAndShowsItInTheAccount()
    {
        var client = await SignedInShopper();

        var clicks = await Task.WhenAll(Subscribe(client), Subscribe(client));
        var again = await Subscribe(client);
        var mine = await Read(await client.GetAsync("api/my-subscriptions"));

        CollectionAssert.AreEquivalent(new[] { HttpStatusCode.Created, HttpStatusCode.OK },
            clicks.Select(c => c.StatusCode).ToArray());
        Assert.AreEqual(HttpStatusCode.OK, again.StatusCode);
        Assert.AreEqual(1, _maxio.CustomerPosts);
        Assert.AreEqual(1, _maxio.SubscriptionPosts);

        var subscription = mine.GetProperty("subscriptions").EnumerateArray().Single();
        Assert.AreEqual("eshop-pro", subscription.GetProperty("planHandle").GetString());
        Assert.AreEqual(299m, subscription.GetProperty("price").GetDecimal());
        Assert.AreEqual("active", subscription.GetProperty("state").GetString());
        Assert.AreEqual(2030, subscription.GetProperty("nextBillingAt").GetDateTimeOffset().Year);
    }

    [TestMethod]
    public async Task RecoversWhenTheConnectionDropsAfterTheCustomerWasCreated()
    {
        var client = await SignedInShopper();
        _maxio.DropAfterCustomerCreate = true;

        var response = await Subscribe(client);

        Assert.AreEqual(HttpStatusCode.Created, response.StatusCode);
        Assert.AreEqual(1, _maxio.CustomerPosts);
    }

    [TestMethod]
    public async Task RecoversWhenTheConnectionDropsAfterTheSubscriptionWasCreated()
    {
        var client = await SignedInShopper();
        _maxio.DropAfterSubscriptionCreate = true;

        var response = await Subscribe(client);

        Assert.AreEqual(HttpStatusCode.Created, response.StatusCode);
        Assert.AreEqual(1, _maxio.SubscriptionPosts);
    }

    [TestMethod]
    public async Task ReportsPendingRatherThanResendingWhenTheResultIsUnknown()
    {
        var client = await SignedInShopper();
        _maxio.DropBeforeSubscriptionCreate = true;

        var first = await Subscribe(client);
        var second = await Subscribe(client);

        Assert.AreEqual(HttpStatusCode.Accepted, first.StatusCode);
        Assert.AreEqual(HttpStatusCode.Accepted, second.StatusCode);
        Assert.AreEqual(1, _maxio.SubscriptionPosts);
    }

    [TestMethod]
    public async Task RejectsAnUnknownOrMissingPlan()
    {
        var client = await SignedInShopper();

        var unknown = await client.PostAsJsonAsync("api/subscriptions", new { planHandle = "nope" });
        var missing = await client.PostAsJsonAsync("api/subscriptions", new { });

        Assert.AreEqual(HttpStatusCode.NotFound, unknown.StatusCode);
        Assert.AreEqual(HttpStatusCode.BadRequest, missing.StatusCode);
        Assert.AreEqual(0, _maxio.CustomerPosts);
    }

    [DataTestMethod]
    [DataRow("")]
    [DataRow("{not json")]
    public async Task AnswersBadRequestForAnUnreadableBody(string body)
    {
        var client = await SignedInShopper();

        var response = await client.PostAsync("api/subscriptions",
            new StringContent(body, System.Text.Encoding.UTF8, "application/json"));

        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
    }

    private static Task<HttpResponseMessage> Subscribe(HttpClient client) =>
        client.PostAsJsonAsync("api/subscriptions", new { planHandle = "eshop-pro" });

    private static async Task<JsonElement> Read(HttpResponseMessage response)
    {
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<JsonElement>();
    }

    private HttpClient Anonymous() => _application.CreateClient(
        new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });

    /// <summary>A new account per test, so tests do not share billing state.</summary>
    private async Task<HttpClient> SignedInShopper()
    {
        var client = Anonymous();
        var name = $"shopper-{Guid.NewGuid():N}@example.com";

        using (var scope = _application.Services.CreateScope())
        {
            var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
            var created = await users.CreateAsync(new ApplicationUser { UserName = name, Email = name }, Password);
            Assert.IsTrue(created.Succeeded);
        }

        var signIn = await Read(await client.PostAsJsonAsync("api/authenticate",
            new { username = name, password = Password }));
        client.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", signIn.GetProperty("token").GetString());
        return client;
    }
}
