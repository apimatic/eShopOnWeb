using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class SubscriptionEndpointsTest
{
    private readonly FakeBillingGateway _billing = new();
    private WebApplicationFactory<Program> _application = new();

    [TestInitialize]
    public void Initialize() => _application = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        builder.ConfigureTestServices(services => services.AddSingleton<IBillingGateway>(_billing)));

    [TestCleanup]
    public void Cleanup() => _application.Dispose();

    private HttpClient NewClient(string? token)
    {
        var client = _application.CreateClient();
        if (token is not null)
        {
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        }
        return client;
    }

    private static StringContent Json(string body) => new(body, Encoding.UTF8, "application/json");

    private static async Task<JsonElement> ReadAsync(HttpResponseMessage response) =>
        JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;

    [TestMethod]
    public async Task RequiresAToken()
    {
        var client = NewClient(token: null);

        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.GetAsync("api/subscription-plans")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.GetAsync("api/my-subscriptions")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized,
            (await client.PostAsync("api/subscriptions", Json("""{"planHandle":"pro"}"""))).StatusCode);
    }

    [TestMethod]
    public async Task SubscribesOnceAndShowsItInTheAccount()
    {
        var client = NewClient(ApiTokenHelper.GetNormalUserToken());
        var before = await ReadAsync(await client.GetAsync("api/my-subscriptions"));
        Assert.AreEqual(0, before.GetProperty("subscriptions").GetArrayLength());

        var first = await client.PostAsync("api/subscriptions", Json("""{"planHandle":"pro"}"""));
        var second = await client.PostAsync("api/subscriptions", Json("""{"planHandle":"pro"}"""));

        Assert.AreEqual(HttpStatusCode.Created, first.StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, second.StatusCode);
        Assert.IsTrue((await ReadAsync(second)).GetProperty("alreadySubscribed").GetBoolean());
        var mine = (await ReadAsync(await client.GetAsync("api/my-subscriptions"))).GetProperty("subscriptions");
        Assert.AreEqual(1, mine.GetArrayLength());
        Assert.AreEqual(299m, mine[0].GetProperty("price").GetDecimal());
        Assert.AreEqual("active", mine[0].GetProperty("state").GetString());
        Assert.AreEqual(2030, mine[0].GetProperty("nextBillingDate").GetDateTimeOffset().Year);
    }

    [DataTestMethod]
    [DataRow("{}", HttpStatusCode.BadRequest)]
    [DataRow("not json", HttpStatusCode.BadRequest)]
    [DataRow("""{"planHandle":"unknown"}""", HttpStatusCode.NotFound)]
    public async Task RejectsBadRequests(string body, HttpStatusCode expected)
    {
        var client = NewClient(ApiTokenHelper.GetNormalUserToken());

        var response = await client.PostAsync("api/subscriptions", Json(body));

        Assert.AreEqual(expected, response.StatusCode);
    }

    [DataTestMethod]
    [DataRow(BillingErrorKind.Rejected, HttpStatusCode.UnprocessableEntity)]
    [DataRow(BillingErrorKind.Unavailable, HttpStatusCode.ServiceUnavailable)]
    [DataRow(BillingErrorKind.Misconfigured, HttpStatusCode.ServiceUnavailable)]
    [DataRow(BillingErrorKind.Unexpected, HttpStatusCode.BadGateway)]
    public async Task MapsBillingFailuresWithoutLeakingInternalDetail(BillingErrorKind kind, HttpStatusCode expected)
    {
        _billing.Failure = new BillingException(kind, "internal detail");

        var response = await NewClient(ApiTokenHelper.GetNormalUserToken()).GetAsync("api/subscription-plans");

        Assert.AreEqual(expected, response.StatusCode);
        Assert.IsFalse((await response.Content.ReadAsStringAsync()).Contains("internal detail"));
    }
}
