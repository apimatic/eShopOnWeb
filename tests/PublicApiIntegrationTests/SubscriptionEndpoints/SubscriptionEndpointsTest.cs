using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.eShopWeb.IntegrationTests.Billing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

/// <summary>
/// The three subscription endpoints end to end through the real host (JWT auth, DI, middleware), with the Maxio
/// SDK's HttpClient pointed at an in-process fake so no test ever reaches a real Maxio site.
/// </summary>
[TestClass]
public class SubscriptionEndpointsTest
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private static (HttpClient Client, FakeMaxio Fake, WebApplicationFactory<Program> Factory) CreateClient(string? token)
    {
        var fake = new FakeMaxio();
        var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            builder.ConfigureTestServices(services =>
                services.AddHttpClient(MaxioAdvancedBilling.ServiceCollectionExtensions.HttpClientName)
                    .ConfigurePrimaryHttpMessageHandler(() => fake)));
        var client = factory.CreateClient();
        if (token is not null)
        {
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        }
        return (client, fake, factory);
    }

    [DataTestMethod]
    [DataRow("GET", "api/subscription-plans")]
    [DataRow("GET", "api/my-subscriptions")]
    [DataRow("POST", "api/subscriptions")]
    public async Task ReturnsUnauthorizedWithoutToken(string method, string path)
    {
        var (client, fake, factory) = CreateClient(token: null);
        using var _ = factory;

        var request = new HttpRequestMessage(new HttpMethod(method), path);
        if (method == "POST")
        {
            request.Content = JsonContent.Create(new { planHandle = "eshop-pro" });
        }
        var response = await client.SendAsync(request);

        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.AreEqual(0, fake.Calls.Count);
    }

    [TestMethod]
    public async Task ListsPlans()
    {
        var (client, _, factory) = CreateClient(ApiTokenHelper.GetNormalUserToken());
        using var _f = factory;

        var response = await client.GetAsync("api/subscription-plans");

        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var handles = body.RootElement.GetProperty("plans").EnumerateArray().Select(p => p.GetProperty("handle").GetString()).ToArray();
        CollectionAssert.AreEqual(new[] { "eshop-pro", "basic-plan" }, handles);
        Assert.AreEqual(299m, body.RootElement.GetProperty("plans")[0].GetProperty("price").GetDecimal());
        Assert.IsFalse(body.RootElement.GetProperty("truncated").GetBoolean());
    }

    [TestMethod]
    public async Task SubscribeThenListMySubscriptions_IsIdempotentPerUserAndPlan()
    {
        var (client, fake, factory) = CreateClient(ApiTokenHelper.GetNormalUserToken());
        using var _f = factory;

        var first = await client.PostAsJsonAsync("api/subscriptions", new { planHandle = "eshop-pro" });
        Assert.AreEqual(HttpStatusCode.Created, first.StatusCode);
        using var firstBody = JsonDocument.Parse(await first.Content.ReadAsStringAsync());
        var subscription = firstBody.RootElement.GetProperty("subscription");
        Assert.AreEqual("eshop-pro", subscription.GetProperty("planHandle").GetString());
        Assert.AreEqual("active", subscription.GetProperty("state").GetString());
        Assert.AreEqual(299m, subscription.GetProperty("price").GetDecimal());
        Assert.IsTrue(subscription.TryGetProperty("nextBillingDate", out var next) && next.ValueKind == JsonValueKind.String);
        Assert.IsTrue(firstBody.RootElement.GetProperty("created").GetBoolean());

        var second = await client.PostAsJsonAsync("api/subscriptions", new { planHandle = "eshop-pro" });
        Assert.AreEqual(HttpStatusCode.OK, second.StatusCode);
        Assert.AreEqual(1, fake.CountCalls(HttpMethod.Post, "/subscriptions.json"));

        var mine = await client.GetAsync("api/my-subscriptions");
        Assert.AreEqual(HttpStatusCode.OK, mine.StatusCode);
        using var mineBody = JsonDocument.Parse(await mine.Content.ReadAsStringAsync());
        var list = mineBody.RootElement.GetProperty("subscriptions");
        Assert.AreEqual(1, list.GetArrayLength());
        Assert.AreEqual(subscription.GetProperty("id").GetInt32(), list[0].GetProperty("id").GetInt32());
    }

    [TestMethod]
    public async Task SubscribeToUnknownPlan_ReturnsBadRequest_WithoutWriting()
    {
        var (client, fake, factory) = CreateClient(ApiTokenHelper.GetNormalUserToken());
        using var _f = factory;

        var response = await client.PostAsJsonAsync("api/subscriptions", new { planHandle = "made-up" });

        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.AreEqual(0, fake.CountCalls(HttpMethod.Post, "/subscriptions.json"));
        Assert.AreEqual(0, fake.CountCalls(HttpMethod.Post, "/customers.json"));
    }

    [TestMethod]
    public async Task ProviderRejection_ReturnsUnprocessableEntity_WithProviderMessage()
    {
        var (client, fake, factory) = CreateClient(ApiTokenHelper.GetNormalUserToken());
        using var _f = factory;
        fake.NextSubscriptionCreate = FakeFault.Reject422;

        var response = await client.PostAsJsonAsync("api/subscriptions", new { planHandle = "eshop-pro" });

        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        StringAssert.Contains(await response.Content.ReadAsStringAsync(), "No payment method");
    }

    [TestMethod]
    public async Task UnknownOutcome_Returns503WithRetryAfter_AndRetryDoesNotDuplicate()
    {
        var (client, fake, factory) = CreateClient(ApiTokenHelper.GetNormalUserToken());
        using var _f = factory;
        fake.NextSubscriptionCreate = FakeFault.DropBeforeLanding;

        var response = await client.PostAsJsonAsync("api/subscriptions", new { planHandle = "eshop-pro" });

        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.IsNotNull(response.Headers.RetryAfter);

        var retry = await client.PostAsJsonAsync("api/subscriptions", new { planHandle = "eshop-pro" });
        Assert.AreEqual(HttpStatusCode.Created, retry.StatusCode);
        Assert.AreEqual(1, fake.SubscriptionCount);
    }
}
