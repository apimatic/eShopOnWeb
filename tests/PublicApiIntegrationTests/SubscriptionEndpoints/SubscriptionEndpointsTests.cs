using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

/// <summary>The three subscription endpoints, through the real PublicApi host, against a fake Maxio.</summary>
[TestClass]
public class SubscriptionEndpointsTests
{
    private static (WebApplicationFactory<Program> Factory, FakeMaxio Fake) HostWithFakeMaxio()
    {
        var fake = new FakeMaxio();
        var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Maxio:ApiKey"] = "test-api-key",
                ["Maxio:BaseUrl"] = "https://maxio.test",
                ["Maxio:ProductFamilyHandle"] = "test-family",
            }));
            builder.ConfigureTestServices(services =>
                services.AddHttpClient(MaxioAdvancedBilling.ServiceCollectionExtensions.HttpClientName)
                    .ConfigurePrimaryHttpMessageHandler(() => fake));
        });
        return (factory, fake);
    }

    private static HttpClient AuthorizedClient(WebApplicationFactory<Program> factory)
    {
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", ApiTokenHelper.GetNormalUserToken());
        return client;
    }

    [TestMethod]
    public async Task Endpoints_RequireAToken()
    {
        var (factory, _) = HostWithFakeMaxio();
        var client = factory.CreateClient();

        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.GetAsync("api/subscription-plans")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.GetAsync("api/my-subscriptions")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.PostAsync("api/subscriptions", Body("eshop-pro"))).StatusCode);
    }

    [TestMethod]
    public async Task SubscriptionPlans_ListsTheFamilyPlans()
    {
        var (factory, fake) = HostWithFakeMaxio();

        var response = await AuthorizedClient(factory).GetAsync("api/subscription-plans");

        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.IsTrue(json.RootElement.GetProperty("isComplete").GetBoolean());
        var handles = json.RootElement.GetProperty("plans").EnumerateArray().Select(p => p.GetProperty("handle").GetString()).ToArray();
        CollectionAssert.AreEquivalent(new[] { "eshop-pro", "basic-plan" }, handles);
        Assert.IsTrue(fake.Requests.All(r => r.Uri.Host == "maxio.test"), "Maxio:BaseUrl must be the base address");
    }

    [TestMethod]
    public async Task Subscribe_DoubleClick_OneSubscription_ThenShownInMySubscriptions()
    {
        var (factory, fake) = HostWithFakeMaxio();
        var client = AuthorizedClient(factory);

        var responses = await Task.WhenAll(
            client.PostAsync("api/subscriptions", Body("eshop-pro")),
            client.PostAsync("api/subscriptions", Body("eshop-pro")));

        foreach (var r in responses)
        {
            Assert.AreEqual(HttpStatusCode.OK, r.StatusCode, await r.Content.ReadAsStringAsync());
        }

        var ids = new List<int>();
        foreach (var r in responses)
        {
            using var doc = JsonDocument.Parse(await r.Content.ReadAsStringAsync());
            var sub = doc.RootElement.GetProperty("subscription");
            Assert.AreEqual("eshop-pro", sub.GetProperty("planHandle").GetString());
            Assert.AreEqual(299m, sub.GetProperty("price").GetDecimal());
            Assert.AreEqual("active", sub.GetProperty("state").GetString());
            Assert.AreNotEqual(JsonValueKind.Null, sub.GetProperty("nextBillingAt").ValueKind);
            ids.Add(sub.GetProperty("subscriptionId").GetInt32());
        }

        Assert.AreEqual(1, ids.Distinct().Count());
        Assert.AreEqual(1, fake.Count(HttpMethod.Post, "/customers.json"));
        Assert.AreEqual(1, fake.Count(HttpMethod.Post, "/subscriptions.json"));

        var mine = await client.GetAsync("api/my-subscriptions");
        Assert.AreEqual(HttpStatusCode.OK, mine.StatusCode);
        using var mineJson = JsonDocument.Parse(await mine.Content.ReadAsStringAsync());
        Assert.AreEqual(ids[0], mineJson.RootElement.GetProperty("subscriptions").EnumerateArray().Single().GetProperty("subscriptionId").GetInt32());
    }

    [TestMethod]
    public async Task Subscribe_InvalidInput_Is400()
    {
        var (factory, fake) = HostWithFakeMaxio();
        var client = AuthorizedClient(factory);

        Assert.AreEqual(HttpStatusCode.BadRequest, (await client.PostAsync("api/subscriptions", Body("no-such-plan"))).StatusCode);
        Assert.AreEqual(HttpStatusCode.BadRequest, (await client.PostAsync("api/subscriptions",
            new StringContent("{}", Encoding.UTF8, "application/json"))).StatusCode);
        Assert.AreEqual(0, fake.Requests.Count(r => r.Method == HttpMethod.Post));
    }

    private static StringContent Body(string planHandle) =>
        new(JsonSerializer.Serialize(new { planHandle }), Encoding.UTF8, "application/json");
}
