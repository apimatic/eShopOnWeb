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
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.eShopWeb.ApplicationCore.Constants;
using Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.Tokens;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

/// <summary>
/// End-to-end tests of the subscription endpoints through the real PublicApi host, with Maxio replaced by
/// <see cref="FakeMaxio"/> under the SDK's own named HttpClient (no network traffic).
/// </summary>
[TestClass]
public class SubscriptionEndpointsTest
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private FakeMaxio _maxio = null!;
    private WebApplicationFactory<Program> _factory = null!;

    [TestInitialize]
    public void Setup()
    {
        _maxio = new FakeMaxio();
        _factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            builder.ConfigureServices(services =>
                services.AddHttpClient(MaxioAdvancedBilling.ServiceCollectionExtensions.HttpClientName)
                    .ConfigurePrimaryHttpMessageHandler(() => _maxio)));
    }

    [TestCleanup]
    public void Cleanup() => _factory.Dispose();

    private HttpClient ClientFor(string userName)
    {
        var client = _factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", Token(userName));
        return client;
    }

    private static string Token(string userName)
    {
        var handler = new JwtSecurityTokenHandler();
        return handler.WriteToken(handler.CreateToken(new SecurityTokenDescriptor
        {
            Subject = new ClaimsIdentity(new[] { new Claim(ClaimTypes.Name, userName) }),
            Expires = DateTime.UtcNow.AddHours(1),
            SigningCredentials = new SigningCredentials(
                new SymmetricSecurityKey(Encoding.ASCII.GetBytes(AuthorizationConstants.JWT_SECRET_KEY)),
                SecurityAlgorithms.HmacSha256Signature),
        }));
    }

    private static Task<HttpResponseMessage> Subscribe(HttpClient client, string plan) =>
        client.PostAsJsonAsync("api/subscriptions", new { planHandle = plan });

    private static async Task<T> Read<T>(HttpResponseMessage response) =>
        (await response.Content.ReadFromJsonAsync<T>(Json))!;

    [TestMethod]
    public async Task EndpointsRequireAuthentication()
    {
        var anonymous = _factory.CreateClient();
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await anonymous.GetAsync("api/subscription-plans")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await anonymous.GetAsync("api/my-subscriptions")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await Subscribe(anonymous, "pro-plan")).StatusCode);
        Assert.AreEqual(0, _maxio.CustomerCreates);
    }

    [TestMethod]
    public async Task ListsPlansOfConfiguredFamilyExcludingArchived()
    {
        var response = await ClientFor("a@example.com").GetAsync("api/subscription-plans");

        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        var body = await Read<ListSubscriptionPlansResponse>(response);
        CollectionAssert.AreEquivalent(new[] { "pro-plan", "basic-plan" }, body.Plans.Select(p => p.Handle).ToArray());
        Assert.AreEqual(299m, body.Plans.Single(p => p.Handle == "pro-plan").Price);
        Assert.IsFalse(body.Truncated);
    }

    [TestMethod]
    public async Task SubscribeCreatesCustomerAndActiveSubscription()
    {
        var response = await Subscribe(ClientFor("demouser@microsoft.com"), "pro-plan");

        Assert.AreEqual(HttpStatusCode.Created, response.StatusCode);
        var body = await Read<CreateSubscriptionResponse>(response);
        Assert.IsTrue(body.Created);
        Assert.AreEqual("active", body.Subscription.State);
        Assert.IsTrue(body.Subscription.IsActive);
        Assert.AreEqual("pro-plan", body.Subscription.PlanHandle);
        Assert.AreEqual(29900, body.Subscription.PriceInCents);
        Assert.IsNotNull(body.Subscription.NextBillingAt);

        Assert.AreEqual(1, _maxio.CustomerCreates);
        Assert.AreEqual("demouser@microsoft.com", _maxio.Customer("demouser@microsoft.com")!.Value.Email);
        Assert.AreEqual(1, _maxio.SubscriptionCreates);
        Assert.AreEqual("remittance", _maxio.LastPaymentCollectionMethod); // invoice-based: no card is captured
    }

    [TestMethod]
    public async Task ConcurrentRepeatedSubscribesCreateOneCustomerAndOneSubscription()
    {
        _maxio.CreateSubscriptionDelay = TimeSpan.FromMilliseconds(300);
        var client = ClientFor("double-click@example.com");

        var responses = await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => Subscribe(client, "pro-plan")));
        var again = await Subscribe(client, "pro-plan");

        Assert.IsTrue(responses.Append(again).All(r => r.IsSuccessStatusCode), "every caller gets the success");
        var bodies = await Task.WhenAll(responses.Append(again).Select(Read<CreateSubscriptionResponse>));
        Assert.AreEqual(1, bodies.Count(b => b.Created));
        Assert.AreEqual(1, bodies.Select(b => b.Subscription.Id).Distinct().Count());
        Assert.AreEqual(1, _maxio.CustomerCreates);
        Assert.AreEqual(1, _maxio.SubscriptionCreates);
    }

    [TestMethod]
    public async Task SubscribeWhoseConnectionDropsAfterProviderActedReportsTheSubscription()
    {
        _maxio.DropNextCreateSubscriptionAfterActing = true;

        var response = await Subscribe(ClientFor("dropped@example.com"), "basic-plan");

        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        var body = await Read<CreateSubscriptionResponse>(response);
        Assert.AreEqual("basic-plan", body.Subscription.PlanHandle);
        Assert.AreEqual(1, _maxio.SubscriptionCreates, "the POST is never resent");
    }

    [TestMethod]
    public async Task SubscribeToPlanOutsideTheFamilyIsRejectedWithoutCallingCreate()
    {
        var response = await Subscribe(ClientFor("a@example.com"), "legacy-plan"); // archived → not offered

        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.AreEqual(0, _maxio.CustomerCreates);
        Assert.AreEqual(0, _maxio.SubscriptionCreates);
    }

    [TestMethod]
    public async Task ProviderValidationErrorIsReturnedAs422WithItsMessages()
    {
        _maxio.RejectCreateSubscriptionWith = "No payment method was on file for the $299.00 balance";

        var response = await Subscribe(ClientFor("a@example.com"), "pro-plan");

        Assert.AreEqual((HttpStatusCode)422, response.StatusCode);
        var body = await Read<BillingErrorResponse>(response);
        CollectionAssert.Contains(body.Errors!.ToList(), "No payment method was on file for the $299.00 balance");
    }

    [TestMethod]
    public async Task ProviderOutageIsReported502WithoutInternals()
    {
        _maxio.ProductsStatus = HttpStatusCode.InternalServerError;

        var response = await ClientFor("a@example.com").GetAsync("api/subscription-plans");

        Assert.AreEqual(HttpStatusCode.BadGateway, response.StatusCode);
        var text = await response.Content.ReadAsStringAsync();
        StringAssert.DoesNotMatch(text, new System.Text.RegularExpressions.Regex("Maxio|Exception|chargify|127\\.0\\.0\\.1"));
    }

    [TestMethod]
    public async Task MySubscriptionsWithoutCustomerIsEmptyAndCreatesNothing()
    {
        var response = await ClientFor("new@example.com").GetAsync("api/my-subscriptions");

        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        Assert.AreEqual(0, (await Read<ListMySubscriptionsResponse>(response)).Subscriptions.Count);
        Assert.AreEqual(0, _maxio.CustomerCreates);
    }

    [TestMethod]
    public async Task SwitchMovesSubscriptionToNewPlanAndRepeatsAreNoOps()
    {
        var id = _maxio.SeedSubscription("switcher@example.com", "pro-plan");
        var client = ClientFor("switcher@example.com");

        var first = await client.PostAsJsonAsync($"api/subscriptions/{id}/switch", new { planHandle = "basic-plan" });
        var second = await client.PostAsJsonAsync($"api/subscriptions/{id}/switch", new { planHandle = "basic-plan" });

        Assert.AreEqual(HttpStatusCode.OK, first.StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, second.StatusCode);
        Assert.IsTrue((await Read<SwitchSubscriptionPlanResponse>(first)).Changed);
        var repeat = await Read<SwitchSubscriptionPlanResponse>(second);
        Assert.IsFalse(repeat.Changed);
        Assert.AreEqual("basic-plan", repeat.Subscription.PlanHandle);
        Assert.AreEqual("basic-plan", _maxio.Subscription(id)!.Handle);
        Assert.AreEqual(1, _maxio.ProductChanges);

        var mine = await Read<ListMySubscriptionsResponse>(await client.GetAsync("api/my-subscriptions"));
        Assert.AreEqual("basic-plan", mine.Subscriptions.Single().PlanHandle);
    }

    [TestMethod]
    public async Task SwitchOrCancelOfAnotherShoppersSubscriptionIs404()
    {
        var id = _maxio.SeedSubscription("owner@example.com", "pro-plan");
        _maxio.SeedSubscription("intruder@example.com", "basic-plan");
        var intruder = ClientFor("intruder@example.com");

        var switched = await intruder.PostAsJsonAsync($"api/subscriptions/{id}/switch", new { planHandle = "basic-plan" });
        var canceled = await intruder.PostAsync($"api/subscriptions/{id}/cancel", null);

        Assert.AreEqual(HttpStatusCode.NotFound, switched.StatusCode);
        Assert.AreEqual(HttpStatusCode.NotFound, canceled.StatusCode);
        Assert.AreEqual("active", _maxio.Subscription(id)!.State);
        Assert.AreEqual("pro-plan", _maxio.Subscription(id)!.Handle);
    }

    [TestMethod]
    public async Task SwitchOfCanceledSubscriptionIsRefused()
    {
        var id = _maxio.SeedSubscription("ended@example.com", "pro-plan", state: "canceled");

        var response = await ClientFor("ended@example.com").PostAsJsonAsync($"api/subscriptions/{id}/switch", new { planHandle = "basic-plan" });

        Assert.AreEqual(HttpStatusCode.Conflict, response.StatusCode);
        Assert.AreEqual(0, _maxio.ProductChanges);
    }

    [TestMethod]
    public async Task CancelEndsSubscriptionAndRepeatsSucceed()
    {
        var id = _maxio.SeedSubscription("canceler@example.com", "pro-plan");
        var client = ClientFor("canceler@example.com");

        var responses = await Task.WhenAll(Enumerable.Range(0, 3).Select(_ => client.PostAsync($"api/subscriptions/{id}/cancel", null)));

        Assert.IsTrue(responses.All(r => r.StatusCode == HttpStatusCode.OK));
        var bodies = await Task.WhenAll(responses.Select(Read<CancelSubscriptionResponse>));
        Assert.IsTrue(bodies.All(b => b.Subscription.State == "canceled" && !b.Subscription.IsActive));
        Assert.AreEqual(1, bodies.Count(b => b.Canceled));
        Assert.AreEqual(1, _maxio.Cancels);
    }

    [TestMethod]
    public async Task CancelWhoseConnectionDropsAfterProviderActedReportsSuccess()
    {
        var id = _maxio.SeedSubscription("drop-cancel@example.com", "basic-plan");
        _maxio.DropNextCancelAfterActing = true;

        var response = await ClientFor("drop-cancel@example.com").PostAsync($"api/subscriptions/{id}/cancel", null);

        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        Assert.AreEqual("canceled", (await Read<CancelSubscriptionResponse>(response)).Subscription.State);
        Assert.AreEqual(1, _maxio.Cancels);
    }
}
