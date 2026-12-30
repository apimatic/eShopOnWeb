using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

/// <summary>
/// Drives the real PublicApi pipeline (JWT auth, routing, endpoints, billing service, error middleware) with
/// Maxio replaced by <see cref="FakeMaxio"/> at the SDK's HttpClient seam.
/// </summary>
[TestClass]
public class SubscriptionEndpointsTest
{
    private static readonly JsonSerializerOptions Json = new() { PropertyNameCaseInsensitive = true };

    private static (HttpClient Client, FakeMaxio Maxio) CreateClient(string? token = null)
    {
        var maxio = new FakeMaxio();
        var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            builder.ConfigureTestServices(services =>
                services.AddHttpClient(MaxioAdvancedBilling.ServiceCollectionExtensions.HttpClientName)
                    .ConfigurePrimaryHttpMessageHandler(() => maxio)));
        var client = factory.CreateClient();
        if (token is not null)
        {
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        }

        return (client, maxio);
    }

    private static StringContent Body(object value) =>
        new(JsonSerializer.Serialize(value), Encoding.UTF8, "application/json");

    [DataTestMethod]
    [DataRow("GET", "api/subscription-plans")]
    [DataRow("GET", "api/my-subscriptions")]
    [DataRow("POST", "api/subscriptions")]
    [DataRow("POST", "api/subscriptions/1/switch")]
    [DataRow("POST", "api/subscriptions/1/cancel")]
    public async Task RequiresBearerToken(string method, string path)
    {
        var (client, maxio) = CreateClient();

        var response = await client.SendAsync(new HttpRequestMessage(new HttpMethod(method), path)
        {
            Content = method == "POST" ? Body(new { planHandle = "eshop-pro" }) : null,
        });

        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.AreEqual(0, maxio.Requests.Count);
    }

    [TestMethod]
    public async Task SubscribeSwitchCancelEndToEnd()
    {
        var (client, maxio) = CreateClient(ApiTokenHelper.GetNormalUserToken());

        var plans = await client.GetFromJson("api/subscription-plans");
        Assert.AreEqual(2, plans.GetProperty("plans").GetArrayLength());

        var subscribe = await client.PostAsync("api/subscriptions", Body(new { planHandle = "eshop-pro" }));
        Assert.AreEqual(HttpStatusCode.OK, subscribe.StatusCode);
        var subscription = JsonDocument.Parse(await subscribe.Content.ReadAsStringAsync()).RootElement.GetProperty("subscription");
        var id = subscription.GetProperty("id").GetInt32();
        Assert.AreEqual("active", subscription.GetProperty("state").GetString());
        Assert.AreEqual("eshop-pro", subscription.GetProperty("planHandle").GetString());
        Assert.AreEqual(299m, subscription.GetProperty("price").GetDecimal());
        Assert.AreEqual("eshop:demouser@microsoft.com", maxio.Customers.Keys.Single());

        var mine = await client.GetFromJson("api/my-subscriptions");
        Assert.AreEqual(id, mine.GetProperty("subscriptions")[0].GetProperty("id").GetInt32());

        var switched = await client.PostAsync($"api/subscriptions/{id}/switch", Body(new { planHandle = "basic-plan" }));
        Assert.AreEqual(HttpStatusCode.OK, switched.StatusCode);
        Assert.AreEqual("basic-plan", maxio.Subscriptions[id].ProductHandle);

        var canceled = await client.PostAsync($"api/subscriptions/{id}/cancel", null);
        Assert.AreEqual(HttpStatusCode.OK, canceled.StatusCode);
        Assert.AreEqual("canceled", maxio.Subscriptions[id].State);
    }

    [TestMethod]
    public async Task SubscribeWithoutPlanIsBadRequest()
    {
        var (client, maxio) = CreateClient(ApiTokenHelper.GetNormalUserToken());

        var response = await client.PostAsync("api/subscriptions", Body(new { }));

        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.AreEqual(0, maxio.Count("POST "));
    }

    [TestMethod]
    public async Task CancelOfUnknownSubscriptionIsNotFound()
    {
        var (client, _) = CreateClient(ApiTokenHelper.GetNormalUserToken());
        await client.PostAsync("api/subscriptions", Body(new { planHandle = "basic-plan" }));

        var response = await client.PostAsync("api/subscriptions/424242/cancel", null);

        Assert.AreEqual(HttpStatusCode.NotFound, response.StatusCode);
    }
}

internal static class HttpClientJsonExtensions
{
    public static async Task<JsonElement> GetFromJson(this HttpClient client, string path)
    {
        var response = await client.GetAsync(path);
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, await response.Content.ReadAsStringAsync());
        return JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;
    }
}
