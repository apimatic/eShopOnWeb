using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.eShopWeb;
using Microsoft.eShopWeb.Infrastructure.Maxio;
using Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;
using Microsoft.eShopWeb.Tests.Maxio;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using System;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Threading.Tasks;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class SubscriptionEndpointsTest
{
    private readonly FakeMaxioSite _site = new();
    private WebApplicationFactory<Program> _application = null!;

    [TestInitialize]
    public void Initialize()
    {
        _application = new WebApplicationFactory<Program>().WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
        {
            // Applied after configuration binding, so a developer's user-secrets never reach these tests.
            services.PostConfigure<MaxioOptions>(options =>
            {
                options.ApiKey = "test-key";
                options.Subdomain = "test-site";
                options.ProductFamilyHandle = "test-family";
                options.BaseUrl = null;
            });
            services.AddHttpClient<IMaxioClient, MaxioClient>().ConfigurePrimaryHttpMessageHandler(() => _site);
        }));
    }

    [TestCleanup]
    public void Cleanup() => _application.Dispose();

    private HttpClient CreateClient(string? token)
    {
        // https, because the redirect from http would drop the Authorization header.
        var client = _application.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });
        if (token is not null) client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    private static StringContent JsonBody(string json) => new(json, Encoding.UTF8, "application/json");

    [TestMethod]
    [DataRow("GET", "api/subscription-plans")]
    [DataRow("GET", "api/my-subscriptions")]
    [DataRow("POST", "api/subscriptions")]
    public async Task ReturnsUnauthorizedWithoutToken(string method, string path)
    {
        var request = new HttpRequestMessage(new HttpMethod(method), path);
        if (method == "POST") request.Content = JsonBody("{\"planHandle\":\"test-pro\"}");

        var response = await CreateClient(null).SendAsync(request);

        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.AreEqual(0, _site.Requests.Count);
    }

    [TestMethod]
    public async Task NormalUserCanBrowseSubscribeAndSeeTheSubscription()
    {
        var client = CreateClient(ApiTokenHelper.GetNormalUserToken());

        var plans = (await client.GetStringAsync("api/subscription-plans")).FromJson<ListSubscriptionPlansResponse>();
        Assert.AreEqual(3, plans!.SubscriptionPlans.Count);

        var created = await client.PostAsync("api/subscriptions", JsonBody("{\"planHandle\":\"test-pro\"}"));
        Assert.AreEqual(HttpStatusCode.Created, created.StatusCode);
        var subscription = (await created.Content.ReadAsStringAsync()).FromJson<CreateSubscriptionResponse>()!.Subscription!;
        Assert.AreEqual("test-pro", subscription.PlanHandle);
        Assert.AreEqual(299.00m, subscription.Price);
        Assert.AreEqual("active", subscription.State);
        Assert.IsNotNull(subscription.NextBillingDate);

        var repeated = await client.PostAsync("api/subscriptions", JsonBody("{\"planHandle\":\"test-pro\"}"));
        Assert.AreEqual(HttpStatusCode.OK, repeated.StatusCode);

        var mine = (await client.GetStringAsync("api/my-subscriptions")).FromJson<ListMySubscriptionsResponse>();
        Assert.AreEqual(1, mine!.Subscriptions.Count);
        Assert.AreEqual(subscription.Id, mine.Subscriptions[0].Id);

        var others = (await CreateClient(ApiTokenHelper.GetAdminUserToken()).GetStringAsync("api/my-subscriptions")).FromJson<ListMySubscriptionsResponse>();
        Assert.AreEqual(0, others!.Subscriptions.Count);
    }

    [TestMethod]
    [DataRow("{}", HttpStatusCode.BadRequest)]
    [DataRow("{\"planHandle\":\" \"}", HttpStatusCode.BadRequest)]
    [DataRow("{not json", HttpStatusCode.BadRequest)]
    [DataRow("", HttpStatusCode.BadRequest)]
    [DataRow("{\"planHandle\":\"nope\"}", HttpStatusCode.NotFound)]
    [DataRow("{\"planHandle\":\"test-card-only\"}", HttpStatusCode.UnprocessableEntity)]
    public async Task SubscribeReportsClientErrors(string body, HttpStatusCode expected)
    {
        var response = await CreateClient(ApiTokenHelper.GetNormalUserToken()).PostAsync("api/subscriptions", JsonBody(body));

        Assert.AreEqual(expected, response.StatusCode);
        Assert.AreEqual(0, _site.Subscriptions.Count);
    }

    [TestMethod]
    public async Task ReturnsServiceUnavailableWithoutUpstreamDetailsWhenMaxioRefusesTheCredentials()
    {
        _site.Intercept = _ => new HttpResponseMessage(HttpStatusCode.Unauthorized) { Content = new StringContent("HTTP Basic: Access denied.") };

        var response = await CreateClient(ApiTokenHelper.GetNormalUserToken()).GetAsync("api/subscription-plans");

        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.IsFalse((await response.Content.ReadAsStringAsync()).Contains("Access denied"));
    }
}
