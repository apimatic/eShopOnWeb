using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.eShopWeb.ApplicationCore.Constants;
using Microsoft.eShopWeb.Infrastructure.Maxio;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class SubscriptionEndpointTests
{
    private const string Plans = "/api/subscription-plans";
    private const string Mine = "/api/my-subscriptions";
    private const string Subscribe = "/api/subscriptions";
    private readonly MaxioHandler _maxio = new();
    private WebApplicationFactory<Program> _app = null!;

    [TestInitialize]
    public void Configure()
    {
        _app = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            builder.ConfigureTestServices(services =>
            {
                services.PostConfigure<MaxioOptions>(options =>
                {
                    options.BaseUrl = "https://billing.invalid/prefix";
                    options.ApiKey = "test-key";
                    options.ProductFamilyHandle = "sample";
                    options.Subdomain = "ignored";
                });
                services.AddHttpClient(nameof(MaxioClient)).ConfigurePrimaryHttpMessageHandler(() => _maxio);
            }));
    }

    [TestCleanup]
    public void Cleanup() => _app.Dispose();

    private async Task<HttpClient> LoginAsync(string username = "demouser@microsoft.com")
    {
        var client = ProgramTest.CreateHttpsClient(_app);
        var response = await client.PostAsJsonAsync("/api/authenticate",
            new { username, password = AuthorizationConstants.DEFAULT_PASSWORD });
        var data = await response.Content.ReadFromJsonAsync<JsonElement>();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", data.GetProperty("token").GetString());
        return client;
    }

    private static Task<HttpResponseMessage> EnrollAsync(HttpClient client) => client.PostAsJsonAsync(Subscribe,
        new { productHandle = "monthly", userId = "other", customerId = 12, email = "other@example.org" });

    [TestMethod]
    public async Task RequiresBearerEvenWithSignInCookie()
    {
        using var client = await LoginAsync();
        client.DefaultRequestHeaders.Authorization = null;
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.GetAsync(Plans)).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.GetAsync(Mine)).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await EnrollAsync(client)).StatusCode);
    }

    [TestMethod]
    public async Task OnlyOffersEligibleProductsAndRejectsInvalidRequestsBeforeWrites()
    {
        using var client = await LoginAsync();
        _maxio.Paginate = true;
        var plans = (await client.GetFromJsonAsync<JsonElement>(Plans)).GetProperty("plans");
        Assert.AreEqual(1, plans.GetArrayLength());
        Assert.AreEqual("monthly", plans[0].GetProperty("handle").GetString());
        Assert.AreEqual(4200, plans[0].GetProperty("priceInCents").GetInt32());
        Assert.AreEqual("CAD", plans[0].GetProperty("currency").GetString());
        foreach (var handle in new[] { null, " ", "card", "archived", "other", "missing" })
        {
            var response = await client.PostAsJsonAsync(Subscribe, new { productHandle = handle });
            Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
        }
        var malformed = new StringContent("{", Encoding.UTF8, "application/json");
        Assert.AreEqual(HttpStatusCode.BadRequest, (await client.PostAsync(Subscribe, malformed)).StatusCode);
        Assert.AreEqual(0, _maxio.CustomerPosts);
        Assert.AreEqual(0, _maxio.SubscriptionPosts);
    }

    [TestMethod]
    public async Task ConcurrentEnrollmentIsIdempotentAndAccountReadsAreLiveAndIsolated()
    {
        using var client = await LoginAsync();
        var before = await client.GetFromJsonAsync<JsonElement>(Mine);
        Assert.AreEqual(0, before.GetProperty("subscriptions").GetArrayLength());
        Assert.AreEqual(0, _maxio.CustomerPosts);
        var responses = await Task.WhenAll(EnrollAsync(client), EnrollAsync(client));
        CollectionAssert.AreEquivalent(new[] { HttpStatusCode.Created, HttpStatusCode.OK },
            responses.Select(r => r.StatusCode).ToArray());
        foreach (var response in responses)
        {
            var item = (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("subscription");
            Assert.AreEqual(789, item.GetProperty("id").GetInt32());
            Assert.AreEqual(3500, item.GetProperty("plan").GetProperty("priceInCents").GetInt32());
            Assert.AreEqual("active", item.GetProperty("state").GetString());
            Assert.AreEqual("2027-02-12T01:00:00-05:00", item.GetProperty("nextBillingAt").GetString());
        }
        Assert.AreEqual(1, _maxio.CustomerPosts);
        Assert.AreEqual(1, _maxio.SubscriptionPosts);
        _maxio.State = "past_due";
        var mine = (await client.GetFromJsonAsync<JsonElement>(Mine)).GetProperty("subscriptions");
        Assert.AreEqual(1, mine.GetArrayLength());
        Assert.AreEqual("past_due", mine[0].GetProperty("state").GetString());

        using var other = await LoginAsync("admin@microsoft.com");
        var theirs = await other.GetFromJsonAsync<JsonElement>(Mine);
        Assert.AreEqual(0, theirs.GetProperty("subscriptions").GetArrayLength());
        _maxio.ReturnWrongCustomer = true;
        Assert.AreEqual(HttpStatusCode.BadGateway, (await client.GetAsync(Mine)).StatusCode);
    }

    [TestMethod]
    public async Task RecoversFromCustomerRaceAndLostSignupResponseWithoutReposting()
    {
        using var client = await LoginAsync();
        _maxio.RaceCreatingCustomer = true;
        _maxio.LoseSignupResponse = true;
        var first = await EnrollAsync(client);
        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, first.StatusCode);
        Assert.IsFalse((await first.Content.ReadAsStringAsync()).Contains("private billing details"));
        Assert.AreEqual(HttpStatusCode.OK, (await EnrollAsync(client)).StatusCode);
        Assert.AreEqual(1, _maxio.CustomerPosts);
        Assert.AreEqual(1, _maxio.SubscriptionPosts);
    }

    [TestMethod]
    public async Task FindsExistingEnrollmentOnReferenceConflict()
    {
        using var client = await LoginAsync();
        _maxio.RaceCreatingSubscription = true;
        _maxio.Paginate = true;
        var response = await EnrollAsync(client);
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        var item = (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("subscription");
        Assert.AreEqual(789, item.GetProperty("id").GetInt32());
        Assert.AreEqual(1, _maxio.SubscriptionPosts);
    }

    [TestMethod]
    public async Task RejectionsAndProviderFailuresDoNotLeakDetails()
    {
        using var client = await LoginAsync();
        _maxio.RejectSignup = true;
        var rejected = await EnrollAsync(client);
        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, rejected.StatusCode);
        Assert.IsFalse((await rejected.Content.ReadAsStringAsync()).Contains("private billing details"));
        _maxio.Failure = HttpStatusCode.Unauthorized;
        var failure = await client.GetAsync(Mine);
        Assert.AreEqual(HttpStatusCode.BadGateway, failure.StatusCode);
        Assert.IsFalse((await failure.Content.ReadAsStringAsync()).Contains("private billing details"));
    }
}
