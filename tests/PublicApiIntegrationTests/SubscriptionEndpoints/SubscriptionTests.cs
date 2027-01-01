using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.eShopWeb.ApplicationCore.Constants;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Maxio;
using Microsoft.eShopWeb.PublicApi.AuthEndpoints;
using Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class SubscriptionTests
{
    private readonly BillingHandler _billing = new();
    private WebApplicationFactory<Program> _factory = null!;
    private HttpClient _client = null!;

    [TestInitialize]
    public void Start()
    {
        _factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            builder.ConfigureServices(services =>
            {
                services.PostConfigure<MaxioOptions>(options =>
                {
                    options.BaseUrl = "https://billing.invalid/prefix";
                    options.ApiKey = "fake-key";
                    options.Subdomain = null;
                    options.ProductFamilyHandle = "demo-family";
                });
                services.AddHttpClient(nameof(MaxioClient)).ConfigurePrimaryHttpMessageHandler(() => _billing);
            }));
        _client = ProgramTest.CreateHttpsClient(_factory);
    }

    [TestCleanup]
    public void Stop()
    {
        _client.Dispose();
        _factory.Dispose();
    }

    private async Task SignIn(string username = "demouser@microsoft.com")
    {
        var login = await _client.PostAsJsonAsync("/api/authenticate", new { username, password = AuthorizationConstants.DEFAULT_PASSWORD });
        var result = await login.Content.ReadFromJsonAsync<AuthenticateResponse>();
        Assert.IsTrue(result!.Result);
        _client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", result.Token);
    }

    private Task<HttpResponseMessage> Subscribe(string productHandle = "selected") =>
        _client.PostAsJsonAsync("/api/subscriptions", new { productHandle });

    private async Task<MySubscriptionsResponse> Mine() =>
        (await _client.GetFromJsonAsync<MySubscriptionsResponse>("/api/my-subscriptions"))!;

    [TestMethod]
    public async Task RequiresBearerTokenEvenWithIdentityCookie()
    {
        await SignIn();
        _client.DefaultRequestHeaders.Authorization = null;
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await _client.GetAsync("/api/subscription-plans")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await Subscribe()).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await _client.GetAsync("/api/my-subscriptions")).StatusCode);
        Assert.AreEqual(0, _billing.Requests);
    }

    [TestMethod]
    public async Task OnlyAvailablePlansCanBePurchasedAndCallerCannotSetIdentity()
    {
        await SignIn();
        var plans = await _client.GetFromJsonAsync<ListPlansResponse>("/api/subscription-plans");
        Assert.AreEqual(new SubscriptionPlan("selected", "Example plan", 1234, "EUR", 3, "month"), plans!.Plans.Single());
        foreach (var handle in new[] { "foreign", "card", "old", "unknown" })
            Assert.AreEqual(HttpStatusCode.NotFound, (await Subscribe(handle)).StatusCode);

        Assert.AreEqual(HttpStatusCode.BadRequest, (await Subscribe(" ")).StatusCode);
        var spoof = await _client.PostAsJsonAsync("/api/subscriptions", new { productHandle = "selected", userId = "other" });
        Assert.AreEqual(HttpStatusCode.BadRequest, spoof.StatusCode);
        Assert.AreEqual(0, _billing.CustomersCreated);
        Assert.AreEqual(0, _billing.SubscriptionsCreated);
    }

    [TestMethod]
    public async Task ConcurrentEnrollmentIsIdempotentAndAccountShowsOnlyCurrentOwnersLiveData()
    {
        await SignIn();
        Assert.AreEqual(0, (await Mine()).Subscriptions.Count);
        Assert.AreEqual(0, _billing.CustomersCreated);

        var responses = await Task.WhenAll(Subscribe(), Subscribe());
        Assert.AreEqual(1, responses.Count(r => r.StatusCode == HttpStatusCode.Created));
        Assert.AreEqual(1, responses.Count(r => r.StatusCode == HttpStatusCode.OK));
        foreach (var response in responses)
        {
            var enrollment = await response.Content.ReadFromJsonAsync<Enrollment>();
            Assert.AreEqual(81L, enrollment!.Subscription.Id);
            Assert.AreEqual("active", enrollment.Subscription.State);
            Assert.AreEqual(1005L, enrollment.Subscription.Plan.PriceInCents);
            Assert.AreEqual(5, enrollment.Subscription.NextBillingDate!.Value.Day);
        }
        Assert.AreEqual(1, _billing.CustomersCreated);
        Assert.AreEqual(1, _billing.SubscriptionsCreated);
        _billing.State = "past_due";
        Assert.AreEqual("past_due", (await Mine()).Subscriptions.Single().State);
        await SignIn("admin@microsoft.com");
        Assert.AreEqual(0, (await Mine()).Subscriptions.Count);
    }

    [TestMethod]
    public async Task ConflictRequiresVerifiedEnrollmentAndWrongOwnerFailsClosed()
    {
        await SignIn();
        _billing.ConflictOnCreate = true;
        Assert.AreEqual(HttpStatusCode.OK, (await Subscribe()).StatusCode);
        _billing.WrongCustomer = true;
        Assert.AreEqual(HttpStatusCode.BadGateway, (await _client.GetAsync("/api/my-subscriptions")).StatusCode);
        Assert.AreEqual(1, _billing.SubscriptionsCreated);
    }

    [TestMethod]
    public async Task LostCreateResponseCanBeRetriedWithoutAnotherWrite()
    {
        await SignIn();
        _billing.LoseCreateResponse = true;
        Assert.AreEqual(HttpStatusCode.GatewayTimeout, (await Subscribe()).StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, (await Subscribe()).StatusCode);
        Assert.AreEqual(1, _billing.CustomersCreated);
        Assert.AreEqual(1, _billing.SubscriptionsCreated);
    }

    [TestMethod]
    [DataRow(HttpStatusCode.Conflict)]
    [DataRow(HttpStatusCode.UnprocessableEntity)]
    public async Task RejectedWriteWithoutExistingSubscriptionDoesNotReportSuccess(HttpStatusCode status)
    {
        await SignIn();
        _billing.RejectCreate = status;
        var response = await Subscribe();
        Assert.AreEqual(status, response.StatusCode);
        Assert.IsFalse((await response.Content.ReadAsStringAsync()).Contains("private billing detail"));
        Assert.AreEqual(0, (await Mine()).Subscriptions.Count);
    }

    [TestMethod]
    public async Task UpstreamFailureIsSanitizedAndDoesNotTriggerCreate()
    {
        await SignIn();
        _billing.Failure = HttpStatusCode.TooManyRequests;
        var response = await _client.GetAsync("/api/my-subscriptions");
        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.IsFalse((await response.Content.ReadAsStringAsync()).Contains("private billing detail"));
        Assert.AreEqual(1, _billing.Requests);
    }
}
