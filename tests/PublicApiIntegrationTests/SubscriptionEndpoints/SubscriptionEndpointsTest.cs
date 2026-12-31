using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.eShopWeb.Infrastructure.Billing.Maxio;
using Microsoft.eShopWeb.TestSupport;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class SubscriptionEndpointsTest
{
    private readonly FakeMaxio _maxio = new();

    // Settings and transport are both replaced, so these tests never reach a real Maxio site.
    private HttpClient NewClient(bool authenticated = true)
    {
        var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseSetting("Maxio:ApiKey", "test-key");
            builder.UseSetting("Maxio:Subdomain", "test-site");
            builder.UseSetting("Maxio:ProductFamilyHandle", _maxio.FamilyHandle);
            builder.UseSetting("Maxio:BaseUrl", "http://maxio.invalid");
            builder.ConfigureTestServices(services => services
                .AddHttpClient(MaxioClient.HttpClientName)
                .ConfigurePrimaryHttpMessageHandler(() => _maxio));
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Maxio:ApiKey"] = "test-key",
                ["Maxio:Subdomain"] = "test-site",
                ["Maxio:ProductFamilyHandle"] = _maxio.FamilyHandle,
                ["Maxio:BaseUrl"] = "http://maxio.invalid"
            }));
        });

        var client = factory.CreateClient();
        if (authenticated)
        {
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", ApiTokenHelper.GetNormalUserToken());
        }

        return client;
    }

    [DataTestMethod]
    [DataRow("GET", "api/subscription-plans")]
    [DataRow("GET", "api/my-subscriptions")]
    [DataRow("POST", "api/subscriptions")]
    public async Task RejectsAnonymousCallers(string method, string url)
    {
        var request = new HttpRequestMessage(new HttpMethod(method), url);
        if (method == "POST") request.Content = JsonContent.Create(new { planHandle = "pro" });

        var response = await NewClient(authenticated: false).SendAsync(request);

        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.AreEqual(0, _maxio.Requests.Count);
    }

    [TestMethod]
    public async Task SubscribesTheTokenUserAndShowsItOnTheirAccount()
    {
        var client = NewClient();

        var plans = await ReadAsync(await client.GetAsync("api/subscription-plans"), HttpStatusCode.OK);
        Assert.AreEqual(2, plans["plans"]!.AsArray().Count);

        // The identity fields in the body must be ignored.
        var body = new { planHandle = "pro", subscriber = new { reference = "someone-else", email = "x@example.com" } };
        var created = await ReadAsync(await client.PostAsJsonAsync("api/subscriptions", body), HttpStatusCode.Created);
        var repeated = await ReadAsync(await client.PostAsJsonAsync("api/subscriptions", body), HttpStatusCode.OK);
        var mine = await ReadAsync(await client.GetAsync("api/my-subscriptions"), HttpStatusCode.OK);

        Assert.AreEqual("demouser@microsoft.com", _maxio.Customers.Single().Reference);
        Assert.IsFalse(created["alreadySubscribed"]!.GetValue<bool>());
        Assert.IsTrue(repeated["alreadySubscribed"]!.GetValue<bool>());
        Assert.AreEqual(299m, created["subscription"]!["price"]!.GetValue<decimal>());
        Assert.AreEqual("active", created["subscription"]!["state"]!.GetValue<string>());
        Assert.IsNotNull(created["subscription"]!["nextBillingAt"]);
        Assert.AreEqual("pro", mine["subscriptions"]!.AsArray().Single()!["planHandle"]!.GetValue<string>());
    }

    [DataTestMethod]
    [DataRow("", HttpStatusCode.BadRequest)]
    [DataRow("nope", HttpStatusCode.NotFound)]
    public async Task RejectsABadPlan(string planHandle, HttpStatusCode expected)
    {
        var response = await NewClient().PostAsJsonAsync("api/subscriptions", new { planHandle });

        Assert.AreEqual(expected, response.StatusCode);
    }

    [TestMethod]
    public async Task TreatsMalformedJsonAsTheCallersError()
    {
        var content = new StringContent("{bad", System.Text.Encoding.UTF8, "application/json");

        var response = await NewClient().PostAsync("api/subscriptions", content);

        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [TestMethod]
    public async Task ReportsAProviderOutageWithoutLeakingDetail()
    {
        _maxio.Intercept = _ => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);

        var response = await NewClient().GetAsync("api/subscription-plans");

        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.IsNotNull(response.Headers.RetryAfter);
        Assert.IsFalse((await response.Content.ReadAsStringAsync()).Contains("maxio", System.StringComparison.OrdinalIgnoreCase));
    }

    private static async Task<JsonNode> ReadAsync(HttpResponseMessage response, HttpStatusCode expected)
    {
        var body = await response.Content.ReadAsStringAsync();
        Assert.AreEqual(expected, response.StatusCode, body + response.Headers.WwwAuthenticate);
        return JsonNode.Parse(body)!;
    }
}
