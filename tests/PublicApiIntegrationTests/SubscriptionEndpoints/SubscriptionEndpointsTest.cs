using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.eShopWeb;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Billing.Maxio;
using Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class SubscriptionEndpointsTest
{
    private readonly FakeMaxio _maxio = new();
    private WebApplicationFactory<Program> _application = new();

    [TestInitialize]
    public void Initialize()
    {
        _application = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            builder.ConfigureTestServices(services =>
            {
                // PostConfigure wins over any real settings in user secrets or the environment.
                services.PostConfigure<MaxioOptions>(options =>
                {
                    options.ApiKey = "test-key";
                    options.Subdomain = "test-site";
                    options.BaseUrl = "http://billing.invalid";
                    options.ProductFamilyHandle = "test-plans";
                });
                services.AddHttpClient(nameof(IBillingGateway)).ConfigurePrimaryHttpMessageHandler(() => _maxio);
            }));
    }

    [TestCleanup]
    public void Cleanup() => _application.Dispose();

    private HttpClient Client(string? token)
    {
        var client = _application.CreateClient();
        if (token is not null)
        {
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        }

        return client;
    }

    private static StringContent Body(string json) => new(json, Encoding.UTF8, "application/json");

    [TestMethod]
    [DataRow("GET", "api/subscription-plans")]
    [DataRow("GET", "api/my-subscriptions")]
    [DataRow("POST", "api/subscriptions")]
    public async Task RequiresAToken(string method, string url)
    {
        var request = new HttpRequestMessage(new HttpMethod(method), url);
        if (method == "POST") request.Content = Body("""{"planHandle":"pro"}""");

        var response = await Client(null).SendAsync(request);

        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.AreEqual(0, _maxio.Subscriptions.Count);
    }

    [TestMethod]
    public async Task ListsPlans()
    {
        var response = await Client(ApiTokenHelper.GetNormalUserToken()).GetAsync("api/subscription-plans");

        response.EnsureSuccessStatusCode();
        var model = (await response.Content.ReadAsStringAsync()).FromJson<ListSubscriptionPlansResponse>();
        CollectionAssert.AreEqual(new[] { "card-only", "basic", "pro" }, model!.Plans.Select(p => p.Handle).ToArray());
        Assert.AreEqual(299m, model.Plans.Single(p => p.Handle == "pro").Price);
    }

    [TestMethod]
    public async Task SubscribesOnceAndShowsItInTheAccount()
    {
        var client = Client(ApiTokenHelper.GetNormalUserToken());

        var first = await client.PostAsync("api/subscriptions", Body("""{"planHandle":"pro"}"""));
        var second = await client.PostAsync("api/subscriptions", Body("""{"planHandle":"pro"}"""));

        Assert.AreEqual(HttpStatusCode.Created, first.StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, second.StatusCode);
        var created = (await first.Content.ReadAsStringAsync()).FromJson<CreateSubscriptionResponse>()!;
        var repeated = (await second.Content.ReadAsStringAsync()).FromJson<CreateSubscriptionResponse>()!;
        Assert.AreEqual(created.Subscription.Id, repeated.Subscription.Id);
        Assert.IsTrue(repeated.AlreadySubscribed);
        Assert.AreEqual("active", created.Subscription.State);
        Assert.AreEqual(299m, created.Subscription.Price);
        Assert.IsNotNull(created.Subscription.NextBillingDate);

        var mine = (await client.GetStringAsync("api/my-subscriptions")).FromJson<ListMySubscriptionsResponse>()!;
        Assert.AreEqual(created.Subscription.Id, mine.Subscriptions.Single().Id);
        Assert.AreEqual("eshopweb:demouser@microsoft.com", (string?)_maxio.Customers.Single()["reference"]);

        var others = (await Client(ApiTokenHelper.GetAdminUserToken()).GetStringAsync("api/my-subscriptions"))
            .FromJson<ListMySubscriptionsResponse>()!;
        Assert.AreEqual(0, others.Subscriptions.Count);
    }

    [TestMethod]
    public async Task CreatesOneSubscriptionForADoubleClick()
    {
        var client = Client(ApiTokenHelper.GetNormalUserToken());

        var responses = await Task.WhenAll(Enumerable.Range(0, 2)
            .Select(_ => client.PostAsync("api/subscriptions", Body("""{"planHandle":"pro"}"""))));

        CollectionAssert.AreEquivalent(new[] { HttpStatusCode.Created, HttpStatusCode.OK },
            responses.Select(r => r.StatusCode).ToArray());
        Assert.AreEqual(1, _maxio.Customers.Count);
        Assert.AreEqual(1, _maxio.Subscriptions.Count);
    }

    [TestMethod]
    [DataRow("""{"planHandle":"no-such-plan"}""", HttpStatusCode.NotFound)]
    [DataRow("""{"planHandle":"card-only"}""", HttpStatusCode.UnprocessableEntity)]
    [DataRow("{}", HttpStatusCode.BadRequest)]
    [DataRow("{not json", HttpStatusCode.BadRequest)]
    public async Task RefusesBadRequests(string body, HttpStatusCode expected)
    {
        var response = await Client(ApiTokenHelper.GetNormalUserToken()).PostAsync("api/subscriptions", Body(body));

        Assert.AreEqual(expected, response.StatusCode);
        Assert.AreEqual(0, _maxio.Customers.Count);
    }
}
