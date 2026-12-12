using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;
using Microsoft.eShopWeb.Tests.Billing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

/// <summary>
/// The subscription endpoints through the real PublicApi host (JWT auth, DI, middleware, EF in-memory, Maxio SDK),
/// with Maxio replaced by <see cref="FakeMaxioServer"/> on the SDK's named HttpClient.
/// </summary>
[TestClass]
public class SubscriptionEndpointsTest
{
    private SubscriptionApiFactory _factory = null!;

    [TestInitialize]
    public void Initialize() => _factory = new SubscriptionApiFactory();

    [TestCleanup]
    public void Cleanup() => _factory.Dispose();

    [TestMethod]
    [DataRow("GET", "api/subscription-plans")]
    [DataRow("GET", "api/my-subscriptions")]
    [DataRow("POST", "api/subscriptions")]
    public async Task RequiresABearerToken(string method, string url)
    {
        var client = _factory.CreateClient();
        var response = await client.SendAsync(new HttpRequestMessage(new HttpMethod(method), url) { Content = Json(new { planHandle = "eshop-pro" }) });

        Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.AreEqual(0, _factory.Maxio.Requests.Count);
    }

    [TestMethod]
    public async Task ListsPlansFromMaxio()
    {
        var response = await AuthorizedClient().GetAsync("api/subscription-plans");

        response.EnsureSuccessStatusCode();
        var model = (await response.Content.ReadAsStringAsync()).FromJson<ListSubscriptionPlansResponse>()!;
        CollectionAssert.AreEquivalent(new[] { "basic-plan", "eshop-pro" }, model.Plans.Select(p => p.Handle).ToArray());
        Assert.AreEqual(299m, model.Plans.Single(p => p.Handle == "eshop-pro").Price);
        Assert.IsFalse(model.IsTruncated);
    }

    [TestMethod]
    public async Task SubscribeConfirmsPlanPriceStateAndNextBillingDateAndIsIdempotent()
    {
        var client = AuthorizedClient();

        var created = await client.PostAsync("api/subscriptions", Json(new { planHandle = "eshop-pro" }));
        Assert.AreEqual(HttpStatusCode.Created, created.StatusCode);
        var model = (await created.Content.ReadAsStringAsync()).FromJson<CreateSubscriptionResponse>()!;
        Assert.AreEqual("created", model.Status);
        Assert.AreEqual("eshop-pro", model.Subscription!.PlanHandle);
        Assert.AreEqual(299m, model.Subscription.Price);
        Assert.AreEqual("active", model.Subscription.State);
        Assert.IsNotNull(model.Subscription.NextBillingAt);

        var repeat = await client.PostAsync("api/subscriptions", Json(new { planHandle = "eshop-pro" }));
        Assert.AreEqual(HttpStatusCode.OK, repeat.StatusCode);
        Assert.AreEqual("already_subscribed", (await repeat.Content.ReadAsStringAsync()).FromJson<CreateSubscriptionResponse>()!.Status);

        var mine = (await (await client.GetAsync("api/my-subscriptions")).Content.ReadAsStringAsync()).FromJson<ListMySubscriptionsResponse>()!;
        Assert.AreEqual(1, mine.Subscriptions.Count);
        Assert.AreEqual(model.Subscription.Id, mine.Subscriptions[0].Id);

        Assert.AreEqual(1, _factory.Maxio.Count(HttpMethod.Post, "/customers.json"));
        Assert.AreEqual(1, _factory.Maxio.Count(HttpMethod.Post, "/subscriptions.json"));
        // The caller's identity comes from the token, never from the request.
        Assert.AreEqual("eshop:demouser@microsoft.com", _factory.Maxio.CustomersByReference.Keys.Single());
    }

    [TestMethod]
    public async Task DoubleClickCreatesOneSubscription()
    {
        _factory.Maxio.SubscriptionPostDelay = TimeSpan.FromMilliseconds(500);
        var client = AuthorizedClient();
        // Create the customer first so both clicks race on the subscription claim itself.
        await client.GetAsync("api/my-subscriptions");

        var responses = await Task.WhenAll(
            client.PostAsync("api/subscriptions", Json(new { planHandle = "eshop-pro" })),
            client.PostAsync("api/subscriptions", Json(new { planHandle = "eshop-pro" })));

        var statuses = responses.Select(r => r.StatusCode).OrderBy(s => (int)s).ToArray();
        Assert.AreEqual(HttpStatusCode.Created, statuses[0], string.Join(",", statuses));
        Assert.IsTrue(statuses[1] is HttpStatusCode.OK or HttpStatusCode.Conflict, string.Join(",", statuses));
        Assert.AreEqual(1, _factory.Maxio.Count(HttpMethod.Post, "/subscriptions.json"));
    }

    [TestMethod]
    public async Task UnknownPlanIsABadRequest()
    {
        var response = await AuthorizedClient().PostAsync("api/subscriptions", Json(new { planHandle = "platinum" }));

        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.AreEqual(0, _factory.Maxio.Count(HttpMethod.Post, "/subscriptions.json"));
    }

    [TestMethod]
    public async Task MaxioRejectionIsSurfacedAs422WithItsMessage()
    {
        _factory.Maxio.SubscriptionPostFaults.Enqueue(WriteFault.Reject);

        var response = await AuthorizedClient().PostAsync("api/subscriptions", Json(new { planHandle = "eshop-pro" }));

        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        StringAssert.Contains(await response.Content.ReadAsStringAsync(), "No payment method was on file");
    }

    [TestMethod]
    public async Task LostResponseIsReportedAsPendingConfirmationNotAsAFailure()
    {
        _factory.Maxio.SubscriptionPostFaults.Enqueue(WriteFault.DropConnectionAfterWriteThenFailLookups);
        var client = AuthorizedClient();

        var response = await client.PostAsync("api/subscriptions", Json(new { planHandle = "eshop-pro" }));

        Assert.AreEqual(HttpStatusCode.Accepted, response.StatusCode);
        Assert.AreEqual("pending_confirmation", (await response.Content.ReadAsStringAsync()).FromJson<CreateSubscriptionResponse>()!.Status);

        _factory.Maxio.FailLookups = false;
        var mine = (await (await client.GetAsync("api/my-subscriptions")).Content.ReadAsStringAsync()).FromJson<ListMySubscriptionsResponse>()!;
        Assert.AreEqual(1, mine.Subscriptions.Count);
        Assert.AreEqual(1, _factory.Maxio.Count(HttpMethod.Post, "/subscriptions.json"));
    }

    private HttpClient AuthorizedClient()
    {
        var client = _factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", ApiTokenHelper.GetNormalUserToken());
        return client;
    }

    private static StringContent Json(object value) =>
        new(JsonSerializer.Serialize(value), Encoding.UTF8, "application/json");

    private sealed class SubscriptionApiFactory : WebApplicationFactory<Program>
    {
        private readonly string _catalogDatabase = "SubscriptionApi-" + Guid.NewGuid();

        public FakeMaxioServer Maxio { get; } = new();

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.ConfigureTestServices(services =>
            {
                services.AddHttpClient(MaxioAdvancedBilling.ServiceCollectionExtensions.HttpClientName)
                    .ConfigurePrimaryHttpMessageHandler(() => Maxio);

                // A catalog database of its own, so claims never leak between tests.
                services.RemoveAll<DbContextOptions<CatalogContext>>();
                var name = _catalogDatabase;
                services.AddDbContext<CatalogContext>(o => o.UseInMemoryDatabase(name));
            });
        }
    }
}
