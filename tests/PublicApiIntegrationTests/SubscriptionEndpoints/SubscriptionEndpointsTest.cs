using System;
using System.Collections.Generic;
using System.IdentityModel.Tokens.Jwt;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.eShopWeb.ApplicationCore.Constants;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.Tokens;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class SubscriptionEndpointsTest
{
    private readonly FakeMaxio _maxio = new();
    private WebApplicationFactory<Program> _application = null!;
    private HttpClient _client = null!;

    [TestInitialize]
    public void Initialize()
    {
        _application = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            builder.ConfigureTestServices(services => services
                .AddHttpClient(nameof(MaxioAdvancedBillingClient))
                .ConfigurePrimaryHttpMessageHandler(() => _maxio)));
        _client = _application.CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://localhost")
        });
        // A new shopper per test: the in-memory database is shared by every host in this process.
        SignIn($"shopper-{Guid.NewGuid():N}@example.com");
    }

    [TestCleanup]
    public void Cleanup() => _application.Dispose();

    [TestMethod]
    public async Task RequiresAToken()
    {
        _client.DefaultRequestHeaders.Authorization = null;

        Assert.AreEqual(HttpStatusCode.Unauthorized, (await _client.GetAsync("api/subscription-plans")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await _client.GetAsync("api/my-subscriptions")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await Subscribe("pro")).StatusCode);
        Assert.AreEqual(0, _maxio.Requests.Count);
    }

    [TestMethod]
    public async Task ListsPlansThatAreNotArchived()
    {
        var body = await GetJson("api/subscription-plans");

        var plans = body.GetProperty("plans").EnumerateArray().ToList();
        CollectionAssert.AreEqual(new[] { "pro", "basic" },
            plans.Select(p => p.GetProperty("productHandle").GetString()).ToArray());
        Assert.AreEqual(299m, plans[0].GetProperty("price").GetDecimal());
        Assert.IsFalse(body.GetProperty("isTruncated").GetBoolean());
    }

    [TestMethod]
    public async Task SubscribesANewShopper()
    {
        var response = await Subscribe("pro");

        Assert.AreEqual(HttpStatusCode.Created, response.StatusCode);
        var subscription = (await Read(response)).GetProperty("subscription");
        Assert.AreEqual("active", subscription.GetProperty("state").GetString());
        Assert.AreEqual(29900, subscription.GetProperty("priceInCents").GetInt32());
        Assert.AreEqual(2027, subscription.GetProperty("nextBillingAt").GetDateTimeOffset().Year);

        var sent = _maxio.Requests.Single(r => r.Path == "/subscriptions.json").Body!;
        StringAssert.Contains(sent, "\"product_handle\":\"pro\"");
        StringAssert.Contains(sent, "\"payment_collection_method\":\"remittance\"");

        var mine = await GetJson("api/my-subscriptions");
        Assert.AreEqual(1, mine.GetProperty("subscriptions").GetArrayLength());
    }

    [TestMethod]
    public async Task ReturnsTheExistingSubscriptionWhenRepeated()
    {
        await Subscribe("pro");

        var response = await Subscribe("pro");

        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        Assert.IsTrue((await Read(response)).GetProperty("alreadySubscribed").GetBoolean());
        AssertWrites(customers: 1, subscriptions: 1);
    }

    [TestMethod]
    public async Task ConcurrentRequestsCreateOneCustomerAndOneSubscription()
    {
        _maxio.WriteDelay = TimeSpan.FromMilliseconds(300);

        var responses = await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => Subscribe("pro")));

        Assert.AreEqual(1, responses.Count(r => r.StatusCode == HttpStatusCode.Created));
        Assert.IsTrue(responses.All(r =>
            r.StatusCode is HttpStatusCode.Created or HttpStatusCode.OK or HttpStatusCode.Conflict));
        AssertWrites(customers: 1, subscriptions: 1);
    }

    [TestMethod]
    public async Task RejectsAPlanThatIsNotListedWithoutWriting()
    {
        foreach (var handle in new[] { "retired", "no-such-plan", " " })
        {
            Assert.AreEqual(HttpStatusCode.BadRequest, (await Subscribe(handle)).StatusCode);
        }

        AssertWrites(customers: 0, subscriptions: 0);
    }

    [TestMethod]
    public async Task ListingDoesNotCreateACustomer()
    {
        var mine = await GetJson("api/my-subscriptions");

        Assert.AreEqual(0, mine.GetProperty("subscriptions").GetArrayLength());
        AssertWrites(customers: 0, subscriptions: 0);
    }

    [TestMethod]
    public async Task PassesOnAProviderRefusalAndAllowsAnotherAttempt()
    {
        _maxio.RefuseSubscriptionWith = HttpStatusCode.UnprocessableEntity;

        var response = await Subscribe("pro");

        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        StringAssert.Contains(await response.Content.ReadAsStringAsync(), "That product cannot be subscribed to.");

        _maxio.RefuseSubscriptionWith = null;
        Assert.AreEqual(HttpStatusCode.Created, (await Subscribe("pro")).StatusCode);
    }

    [TestMethod]
    public async Task FindsTheSubscriptionWhenTheConnectionDropsAfterItWasCreated()
    {
        _maxio.SubscriptionFault = FakeMaxio.Fault.DropAfterApplying;

        var response = await Subscribe("pro");

        Assert.AreEqual(HttpStatusCode.Created, response.StatusCode);
        AssertWrites(customers: 1, subscriptions: 1);
    }

    [TestMethod]
    public async Task HoldsFurtherAttemptsWhenTheOutcomeCannotBeEstablished()
    {
        _maxio.SubscriptionFault = FakeMaxio.Fault.DropBeforeApplying;

        var first = await Subscribe("pro");
        _maxio.SubscriptionFault = FakeMaxio.Fault.None;
        var second = await Subscribe("pro");

        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, first.StatusCode);
        Assert.AreEqual(HttpStatusCode.Conflict, second.StatusCode);
        AssertWrites(customers: 1, subscriptions: 1);
    }

    [TestMethod]
    public async Task FindsTheCustomerWhenTheConnectionDropsAfterItWasCreated()
    {
        _maxio.CustomerFault = FakeMaxio.Fault.DropAfterApplying;

        var response = await Subscribe("pro");

        Assert.AreEqual(HttpStatusCode.Created, response.StatusCode);
        AssertWrites(customers: 1, subscriptions: 1);
    }

    [TestMethod]
    public async Task SendsASubscriptionCreateOnlyOnceWhenTheProviderIsUnavailable()
    {
        _maxio.RefuseSubscriptionWith = HttpStatusCode.ServiceUnavailable;

        var response = await Subscribe("pro");

        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        AssertWrites(customers: 1, subscriptions: 1);
    }

    [TestMethod]
    public async Task ReportsRejectedCredentialsAsAServerFaultWithoutLeakingDetail()
    {
        _maxio.FailEverythingWith = HttpStatusCode.Unauthorized;

        var response = await _client.GetAsync("api/subscription-plans");

        Assert.AreEqual(HttpStatusCode.BadGateway, response.StatusCode);
        var body = await response.Content.ReadAsStringAsync();
        Assert.IsFalse(body.Contains("maxio.invalid") || body.Contains("Exception"), body);
    }

    private void AssertWrites(int customers, int subscriptions)
    {
        Assert.AreEqual(customers, _maxio.Count(HttpMethod.Post, "/customers.json"), "customer creates");
        Assert.AreEqual(subscriptions, _maxio.Count(HttpMethod.Post, "/subscriptions.json"), "subscription creates");
    }

    private Task<HttpResponseMessage> Subscribe(string productHandle) =>
        _client.PostAsJsonAsync("api/subscriptions", new { productHandle });

    private async Task<JsonElement> GetJson(string path)
    {
        var response = await _client.GetAsync(path);
        response.EnsureSuccessStatusCode();
        return await Read(response);
    }

    private static async Task<JsonElement> Read(HttpResponseMessage response) =>
        JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;

    private void SignIn(string userName)
    {
        var key = Encoding.ASCII.GetBytes(AuthorizationConstants.JWT_SECRET_KEY);
        var handler = new JwtSecurityTokenHandler();
        var token = handler.CreateToken(new SecurityTokenDescriptor
        {
            Subject = new ClaimsIdentity(new List<Claim> { new(ClaimTypes.Name, userName) }),
            Expires = DateTime.UtcNow.AddHours(1),
            SigningCredentials = new SigningCredentials(new SymmetricSecurityKey(key), SecurityAlgorithms.HmacSha256Signature)
        });
        _client.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", handler.WriteToken(token));
    }
}
