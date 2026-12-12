using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.eShopWeb;
using Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class SubscriptionEndpointsTest
{
    private static FakeMaxio _fake = null!;
    private static WebApplicationFactory<Program> _factory = null!;

    [ClassInitialize]
    public static void Init(TestContext _)
    {
        _fake = new FakeMaxio();
        _factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            builder.ConfigureTestServices(services =>
                services.AddHttpClient(MaxioAdvancedBilling.ServiceCollectionExtensions.HttpClientName)
                    .ConfigurePrimaryHttpMessageHandler(() => _fake)));
    }

    [ClassCleanup]
    public static void Cleanup() => _factory.Dispose();

    private static HttpClient Client(string? token)
    {
        var client = _factory.CreateClient();
        if (token is not null)
        {
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        }

        return client;
    }

    private static StringContent Subscribe(string planHandle) =>
        new($"{{\"planHandle\":\"{planHandle}\"}}", Encoding.UTF8, "application/json");

    [TestMethod]
    [DataRow("api/subscription-plans")]
    [DataRow("api/my-subscriptions")]
    public async Task ReadsRequireAToken(string route)
    {
        var response = await Client(null).GetAsync(route);

        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    public async Task SubscribeRequiresAToken()
    {
        var response = await Client(null).PostAsync("api/subscriptions", Subscribe("eshop-pro"));

        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [TestMethod]
    public async Task ListsPlans()
    {
        var response = await Client(ApiTokenHelper.GetNormalUserToken()).GetAsync("api/subscription-plans");
        response.EnsureSuccessStatusCode();
        var model = (await response.Content.ReadAsStringAsync()).FromJson<ListSubscriptionPlansResponse>();

        Assert.AreEqual(2, model!.Plans.Count);
        Assert.IsFalse(model.Truncated);
    }

    [TestMethod]
    public async Task SubscribeTwiceReturnsTheSameSubscriptionAndShowsItInMySubscriptions()
    {
        var client = Client(ApiTokenHelper.GetAdminUserToken());

        var first = await client.PostAsync("api/subscriptions", Subscribe("basic-plan"));
        var second = await client.PostAsync("api/subscriptions", Subscribe("basic-plan"));
        first.EnsureSuccessStatusCode();
        second.EnsureSuccessStatusCode();
        var a = (await first.Content.ReadAsStringAsync()).FromJson<CreateSubscriptionResponse>()!.Subscription;
        var b = (await second.Content.ReadAsStringAsync()).FromJson<CreateSubscriptionResponse>()!.Subscription;

        Assert.AreEqual(a.Id, b.Id);
        Assert.AreEqual("basic-plan", a.PlanHandle);
        Assert.AreEqual(29m, a.Price);
        Assert.AreEqual("active", a.State);
        Assert.IsNotNull(a.NextBillingAt);

        var mine = (await (await client.GetAsync("api/my-subscriptions")).Content.ReadAsStringAsync())
            .FromJson<ListMySubscriptionsResponse>()!;
        Assert.IsTrue(mine.Subscriptions.Exists(s => s.Id == a.Id));
    }

    [TestMethod]
    public async Task SubscribeToAnUnknownPlanIsABadRequest()
    {
        var response = await Client(ApiTokenHelper.GetNormalUserToken()).PostAsync("api/subscriptions", Subscribe("no-such-plan"));

        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [TestMethod]
    public async Task SubscribeWithoutAPlanIsABadRequest()
    {
        var response = await Client(ApiTokenHelper.GetNormalUserToken()).PostAsync("api/subscriptions",
            new StringContent("{}", Encoding.UTF8, "application/json"));

        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
    }
}
