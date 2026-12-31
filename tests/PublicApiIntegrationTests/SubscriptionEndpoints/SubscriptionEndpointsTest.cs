using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Billing.Maxio;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading.Tasks;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class SubscriptionEndpointsTest
{
    private readonly FakeMaxio _maxio = new();

    private HttpClient CreateClient(string? token = null, bool configured = true)
    {
        var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            // Overrides whatever user secrets this machine holds: tests never call the real service.
            builder.UseSetting("Maxio:ApiKey", configured ? "test-key" : "");
            builder.UseSetting("Maxio:Subdomain", "test-site");
            builder.UseSetting("Maxio:ProductFamilyHandle", "test-family");
            builder.UseSetting("Maxio:BaseUrl", "http://maxio.test");
            builder.ConfigureTestServices(services => services
                .AddHttpClient<IBillingGateway, MaxioBillingGateway>()
                .ConfigurePrimaryHttpMessageHandler(() => _maxio));
        });

        var client = factory.CreateClient();
        if (token is not null)
        {
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        }

        return client;
    }

    private static StringContent Body(string json) => new(json, Encoding.UTF8, "application/json");

    [DataTestMethod]
    [DataRow("GET", "api/subscription-plans")]
    [DataRow("GET", "api/my-subscriptions")]
    [DataRow("POST", "api/subscriptions")]
    public async Task RequiresAToken(string method, string url)
    {
        var request = new HttpRequestMessage(new HttpMethod(method), url) { Content = Body("""{"planHandle":"pro"}""") };

        var response = await CreateClient().SendAsync(request);

        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    public async Task RejectsATokenForAnUnknownUser()
    {
        // Signed correctly, but no such account exists.
        var client = CreateClient(ApiTokenHelper.GetUnknownUserToken());

        var response = await client.GetAsync("api/my-subscriptions");

        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    public async Task SubscribesOnceAndShowsTheSubscription()
    {
        var client = CreateClient(ApiTokenHelper.GetNormalUserToken());

        var plans = await client.GetFromJsonAsync<JsonNode>("api/subscription-plans");
        Assert.AreEqual("pro", plans!["plans"]![0]!["handle"]!.GetValue<string>());

        var first = await client.PostAsync("api/subscriptions", Body("""{"planHandle":"pro"}"""));
        var second = await client.PostAsync("api/subscriptions", Body("""{"planHandle":"pro"}"""));

        Assert.AreEqual(HttpStatusCode.Created, first.StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, second.StatusCode);
        Assert.AreEqual(1, _maxio.SubscriptionCount);

        var mine = await client.GetFromJsonAsync<JsonNode>("api/my-subscriptions");
        var subscription = mine!["subscriptions"]!.AsArray().Single()!;
        Assert.AreEqual("active", subscription["state"]!.GetValue<string>());
        Assert.AreEqual(299m, subscription["price"]!.GetValue<decimal>());
        Assert.IsNotNull(subscription["nextBillingDate"]);
    }

    [DataTestMethod]
    [DataRow("""{}""", HttpStatusCode.BadRequest)]
    [DataRow("""{broken""", HttpStatusCode.BadRequest)]
    [DataRow("""{"planHandle":"missing"}""", HttpStatusCode.NotFound)]
    public async Task RejectsInvalidRequests(string body, HttpStatusCode expected)
    {
        var response = await CreateClient(ApiTokenHelper.GetNormalUserToken()).PostAsync("api/subscriptions", Body(body));

        Assert.AreEqual(expected, response.StatusCode);
    }

    [TestMethod]
    public async Task ReportsUnconfiguredBillingAsUnavailable()
    {
        var response = await CreateClient(ApiTokenHelper.GetNormalUserToken(), configured: false)
            .GetAsync("api/subscription-plans");

        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, response.StatusCode);
    }
}
