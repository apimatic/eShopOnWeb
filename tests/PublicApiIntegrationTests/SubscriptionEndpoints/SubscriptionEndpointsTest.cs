using System;
using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.eShopWeb.ApplicationCore.Constants;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.Tokens;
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
            builder.ConfigureTestServices(services => services
                .AddHttpClient(MaxioAdvancedBilling.ServiceCollectionExtensions.HttpClientName)
                .ConfigurePrimaryHttpMessageHandler(() => _maxio)));
    }

    [TestCleanup]
    public void Cleanup() => _application.Dispose();

    [TestMethod]
    public async Task RequiresABearerToken()
    {
        var client = NewClient();

        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.GetAsync("api/subscription-plans")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.GetAsync("api/my-subscriptions")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await Subscribe(client, "pro")).StatusCode);
        Assert.AreEqual(0, _maxio.Writes.Count);
    }

    [TestMethod]
    public async Task ListsPlansOfTheConfiguredFamily()
    {
        var client = await NewShopper();

        var body = await Json(await client.GetAsync("api/subscription-plans"), HttpStatusCode.OK);

        var plans = body.GetProperty("plans");
        Assert.AreEqual(2, plans.GetArrayLength());
        Assert.AreEqual("pro", plans[0].GetProperty("handle").GetString());
        Assert.AreEqual(299m, plans[0].GetProperty("price").GetDecimal());
    }

    [TestMethod]
    public async Task SubscribesOnceAndShowsItInTheAccount()
    {
        var client = await NewShopper();

        var empty = await Json(await client.GetAsync("api/my-subscriptions"), HttpStatusCode.OK);
        Assert.AreEqual(0, empty.GetProperty("subscriptions").GetArrayLength());
        Assert.AreEqual(0, _maxio.Writes.Count, "Reading must not create a customer.");

        var created = await Json(await Subscribe(client, "pro"), HttpStatusCode.Created);
        var repeated = await Json(await Subscribe(client, "pro"), HttpStatusCode.OK);
        var mine = await Json(await client.GetAsync("api/my-subscriptions"), HttpStatusCode.OK);

        var subscription = created.GetProperty("subscription");
        Assert.AreEqual("pro", subscription.GetProperty("planHandle").GetString());
        Assert.AreEqual(299m, subscription.GetProperty("price").GetDecimal());
        Assert.AreEqual("active", subscription.GetProperty("state").GetString());
        Assert.AreEqual(2030, subscription.GetProperty("nextBillingDate").GetDateTimeOffset().Year);
        Assert.AreEqual("already_subscribed", repeated.GetProperty("result").GetString());
        Assert.AreEqual(1, mine.GetProperty("subscriptions").GetArrayLength());
        Assert.AreEqual(1, _maxio.CustomerCreates);
        Assert.AreEqual(1, _maxio.SubscriptionCreates);
        StringAssert.Contains(_maxio.LastSubscriptionRequest, "\"payment_collection_method\":\"remittance\"");
    }

    [TestMethod]
    public async Task DoubleClickCreatesOneCustomerAndOneSubscription()
    {
        var client = await NewShopper();
        _maxio.HoldSubscriptionCreate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var first = Subscribe(client, "pro");
        await _maxio.SubscriptionCreateStarted.Task.WaitAsync(TimeSpan.FromSeconds(20));
        var second = await Subscribe(client, "pro");
        _maxio.HoldSubscriptionCreate.SetResult();

        Assert.AreEqual(HttpStatusCode.Conflict, second.StatusCode);
        Assert.AreEqual(HttpStatusCode.Created, (await first).StatusCode);
        Assert.AreEqual(1, _maxio.CustomerCreates);
        Assert.AreEqual(1, _maxio.SubscriptionCreates);
    }

    [TestMethod]
    public async Task SettlesALostSubscriptionReplyWithoutResending()
    {
        var client = await NewShopper();
        _maxio.CreateSubscriptionBehaviour = WriteBehaviour.ApplyThenDropConnection;

        var created = await Json(await Subscribe(client, "pro"), HttpStatusCode.Created);

        Assert.AreEqual("active", created.GetProperty("subscription").GetProperty("state").GetString());
        Assert.AreEqual(1, _maxio.SubscriptionCreates);
    }

    [TestMethod]
    public async Task ReportsPendingAndDoesNotResendWhileTheOutcomeIsUnknown()
    {
        var client = await NewShopper();
        _maxio.CreateSubscriptionBehaviour = WriteBehaviour.DropConnection;

        var first = await Json(await Subscribe(client, "pro"), HttpStatusCode.Accepted);
        _maxio.CreateSubscriptionBehaviour = WriteBehaviour.Succeed;
        var again = await Json(await Subscribe(client, "pro"), HttpStatusCode.Accepted);
        var otherPlan = await Subscribe(client, "basic");

        Assert.AreEqual("pending", first.GetProperty("result").GetString());
        Assert.AreEqual("pending", again.GetProperty("result").GetString());
        Assert.AreEqual(HttpStatusCode.Conflict, otherPlan.StatusCode);
        Assert.AreEqual(1, _maxio.SubscriptionCreates);
    }

    [TestMethod]
    public async Task SettlesALostCustomerReply()
    {
        var client = await NewShopper();
        _maxio.CreateCustomerBehaviour = WriteBehaviour.ApplyThenDropConnection;

        await Json(await Subscribe(client, "pro"), HttpStatusCode.Created);

        Assert.AreEqual(1, _maxio.CustomerCreates);
        Assert.AreEqual(1, _maxio.SubscriptionCreates);
    }

    [TestMethod]
    public async Task CanBeRetriedAfterTheCustomerWriteNeverLanded()
    {
        var client = await NewShopper();
        _maxio.CreateCustomerBehaviour = WriteBehaviour.DropConnection;

        var failed = await Subscribe(client, "pro");
        _maxio.CreateCustomerBehaviour = WriteBehaviour.Succeed;
        var retried = await Subscribe(client, "pro");

        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, failed.StatusCode);
        Assert.AreEqual(HttpStatusCode.Created, retried.StatusCode);
        Assert.AreEqual(1, _maxio.SubscriptionCreates);
    }

    [TestMethod]
    public async Task PassesOnARefusalAndAllowsAnotherAttempt()
    {
        var client = await NewShopper();
        _maxio.CreateSubscriptionBehaviour = WriteBehaviour.Reject;

        var refused = await Subscribe(client, "pro");
        var message = await refused.Content.ReadAsStringAsync();
        _maxio.CreateSubscriptionBehaviour = WriteBehaviour.Succeed;
        var retried = await Subscribe(client, "pro");

        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, refused.StatusCode);
        StringAssert.Contains(message, "Coupon is not valid");
        Assert.AreEqual(HttpStatusCode.Created, retried.StatusCode);
    }

    [TestMethod]
    public async Task RejectsAPlanTheStoreDoesNotOfferBeforeWritingAnything()
    {
        var client = await NewShopper();

        Assert.AreEqual(HttpStatusCode.BadRequest, (await Subscribe(client, "enterprise")).StatusCode);
        Assert.AreEqual(HttpStatusCode.BadRequest, (await Subscribe(client, "")).StatusCode);
        Assert.AreEqual(0, _maxio.Writes.Count);
    }

    [TestMethod]
    public async Task DoesNotBlameTheShopperForOurCredentials()
    {
        var client = await NewShopper();
        _maxio.FailEverythingWith = HttpStatusCode.Unauthorized;

        var response = await client.GetAsync("api/subscription-plans");
        var message = await response.Content.ReadAsStringAsync();

        Assert.AreEqual(HttpStatusCode.BadGateway, response.StatusCode);
        Assert.IsFalse(message.Contains("chargify"), "Provider addresses must not reach the caller.");
    }

    private HttpClient NewClient() => _application.CreateClient(
        new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });

    /// <summary>A new store user per test: the in-memory database is shared by the whole test run.</summary>
    private async Task<HttpClient> NewShopper()
    {
        var email = $"shopper.{Guid.NewGuid():N}@example.com";
        var client = NewClient();

        using (var scope = _application.Services.CreateScope())
        {
            var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
            var result = await users.CreateAsync(new ApplicationUser { UserName = email, Email = email });
            Assert.IsTrue(result.Succeeded);
        }

        var handler = new JwtSecurityTokenHandler();
        var token = handler.CreateToken(new SecurityTokenDescriptor
        {
            Subject = new ClaimsIdentity(new[] { new Claim(ClaimTypes.Name, email) }),
            Expires = DateTime.UtcNow.AddHours(1),
            SigningCredentials = new SigningCredentials(
                new SymmetricSecurityKey(Encoding.ASCII.GetBytes(AuthorizationConstants.JWT_SECRET_KEY)),
                SecurityAlgorithms.HmacSha256Signature)
        });
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", handler.WriteToken(token));
        return client;
    }

    private static Task<HttpResponseMessage> Subscribe(HttpClient client, string planHandle) =>
        client.PostAsJsonAsync("api/subscriptions", new { planHandle });

    private static async Task<JsonElement> Json(HttpResponseMessage response, HttpStatusCode expected)
    {
        var body = await response.Content.ReadAsStringAsync();
        Assert.AreEqual(expected, response.StatusCode, body);
        return JsonDocument.Parse(body).RootElement.Clone();
    }
}
