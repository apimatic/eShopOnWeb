using System;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.eShopWeb.IntegrationTests.Billing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class SubscriptionEndpointsTest
{
    private readonly FakeMaxio _maxio = new();
    private WebApplicationFactory<Program> _application = null!;

    [TestInitialize]
    public void Initialize()
    {
        _application = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            builder.ConfigureTestServices(services =>
                services.AddHttpClient(MaxioAdvancedBilling.ServiceCollectionExtensions.HttpClientName)
                    .ConfigurePrimaryHttpMessageHandler(() => _maxio)));
    }

    [TestCleanup]
    public void Cleanup() => _application.Dispose();

    [TestMethod]
    [DataRow("GET", "api/subscription-plans")]
    [DataRow("POST", "api/subscriptions")]
    [DataRow("GET", "api/my-subscriptions")]
    public async Task RequiresAToken(string method, string route)
    {
        var request = new HttpRequestMessage(new HttpMethod(method), route);
        if (method == "POST")
        {
            request.Content = JsonContent.Create(new { planHandle = "gold" });
        }

        var response = await _application.CreateClient().SendAsync(request);

        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.AreEqual(0, _maxio.Requests.Count);
    }

    [TestMethod]
    public async Task BrowsesSubscribesAndSeesTheSubscription()
    {
        var client = NewShopperClient();

        var plans = await client.GetFromJsonAsync<JsonElement>("api/subscription-plans");
        var plan = plans.GetProperty("subscriptionPlans")[0];
        Assert.AreEqual("gold", plan.GetProperty("handle").GetString());
        Assert.AreEqual(299.00m, plan.GetProperty("price").GetDecimal());
        Assert.IsFalse(plans.GetProperty("truncated").GetBoolean());

        var created = await client.PostAsJsonAsync("api/subscriptions", new { planHandle = "gold" });
        Assert.AreEqual(HttpStatusCode.Created, created.StatusCode);
        var subscription = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("subscription");
        Assert.AreEqual("Gold", subscription.GetProperty("planName").GetString());
        Assert.AreEqual(299.00m, subscription.GetProperty("price").GetDecimal());
        Assert.AreEqual("active", subscription.GetProperty("state").GetString());
        Assert.AreEqual(DateTimeOffset.Parse("2030-02-01T00:00:00Z"), subscription.GetProperty("nextBillingDate").GetDateTimeOffset());

        var repeated = await client.PostAsJsonAsync("api/subscriptions", new { planHandle = "gold" });
        Assert.AreEqual(HttpStatusCode.OK, repeated.StatusCode);
        Assert.AreEqual(1, _maxio.Subscriptions.Count);

        var mine = await client.GetFromJsonAsync<JsonElement>("api/my-subscriptions");
        Assert.AreEqual(1, mine.GetProperty("subscriptions").GetArrayLength());
        Assert.AreEqual(subscription.GetProperty("id").GetInt32(), mine.GetProperty("subscriptions")[0].GetProperty("id").GetInt32());
    }

    [TestMethod]
    [DataRow("{}")]
    [DataRow("{\"planHandle\":\" \"}")]
    [DataRow("{\"planHandle\":\"no-such-plan\"}")]
    [DataRow("{not json")]
    public async Task RefusesABadRequest(string body)
    {
        var response = await NewShopperClient().PostAsync("api/subscriptions", new StringContent(body, Encoding.UTF8, "application/json"));

        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.AreEqual(0, _maxio.Customers.Count);
    }

    [TestMethod]
    [DataRow(HttpStatusCode.UnprocessableEntity, HttpStatusCode.UnprocessableEntity)]
    [DataRow(HttpStatusCode.Unauthorized, HttpStatusCode.BadGateway)]
    [DataRow(HttpStatusCode.TooManyRequests, HttpStatusCode.ServiceUnavailable)]
    [DataRow(HttpStatusCode.InternalServerError, HttpStatusCode.Accepted)]
    public async Task TranslatesAFailedCreate(HttpStatusCode fromMaxio, HttpStatusCode expected)
    {
        _maxio.Before = r => r.Method == HttpMethod.Post && r.RequestUri!.AbsolutePath.EndsWith("/subscriptions.json")
            ? FakeMaxio.Json(fromMaxio, new JsonObject { ["errors"] = new JsonArray("Told by Maxio.") })
            : null;

        var response = await NewShopperClient().PostAsJsonAsync("api/subscriptions", new { planHandle = "gold" });

        Assert.AreEqual(expected, response.StatusCode);
        var text = await response.Content.ReadAsStringAsync();
        Assert.AreEqual(fromMaxio == HttpStatusCode.UnprocessableEntity, text.Contains("Told by Maxio."));
    }

    /// <summary>A shopper of its own per test: the in-memory database is shared by the whole process.</summary>
    private HttpClient NewShopperClient()
    {
        var client = _application.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", ApiTokenHelper.CreateToken($"{Guid.NewGuid():N}@example.com", []));
        return client;
    }
}
