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
using Microsoft.eShopWeb.PublicApi.Billing;
using Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

/// <summary>The real PublicApi host, with the Maxio SDK's HttpClient pointed at <see cref="FakeMaxio"/>.</summary>
public sealed class MaxioStubApplication : WebApplicationFactory<Program>
{
    public FakeMaxio Maxio { get; } = new();

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.ConfigureTestServices(services =>
            services.AddHttpClient(MaxioAdvancedBilling.ServiceCollectionExtensions.HttpClientName)
                .ConfigurePrimaryHttpMessageHandler(() => Maxio));
    }
}

[TestClass]
public class SubscriptionEndpointsTest
{
    private static readonly JsonSerializerOptions Json = new() { PropertyNameCaseInsensitive = true };

    private MaxioStubApplication _app = null!;

    [TestInitialize]
    public void Init() => _app = new MaxioStubApplication();

    [TestCleanup]
    public void Cleanup() => _app.Dispose();

    private HttpClient ClientFor(string userName)
    {
        var client = _app.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", ApiTokenHelper.GetTokenFor(userName));
        return client;
    }

    private static StringContent Body(object value) => new(JsonSerializer.Serialize(value), Encoding.UTF8, "application/json");

    private static async Task<T> Read<T>(HttpResponseMessage response) =>
        JsonSerializer.Deserialize<T>(await response.Content.ReadAsStringAsync(), Json)!;

    [TestMethod]
    public async Task EndpointsRequireAToken()
    {
        var client = _app.CreateClient();
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.GetAsync("api/subscription-plans")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.GetAsync("api/my-subscriptions")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.PostAsync("api/subscriptions", Body(new { planHandle = "eshop-pro" }))).StatusCode);
        Assert.AreEqual(0, _app.Maxio.Requests.Count);
    }

    [TestMethod]
    public async Task ListsNonArchivedPlansOfTheConfiguredFamilyWithSiteCurrency()
    {
        var response = await ClientFor("plans@example.com").GetAsync("api/subscription-plans");

        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        var model = await Read<ListSubscriptionPlansResponse>(response);
        CollectionAssert.AreEquivalent(new[] { "basic-plan", "eshop-pro" }, model.Plans.Select(p => p.Handle).ToArray());
        Assert.IsTrue(model.IsComplete);
        var pro = model.Plans.Single(p => p.Handle == "eshop-pro");
        Assert.AreEqual(29900, pro.PriceInCents);
        Assert.AreEqual(299m, pro.Price);
        Assert.AreEqual("USD", pro.Currency);
        Assert.AreEqual("month", pro.IntervalUnit);
        // Base address derived from Maxio:Subdomain.
        Assert.IsTrue(_app.Maxio.RequestUris.All(u => u.Host == "test-site.chargify.com"));
        Assert.IsTrue(_app.Maxio.RequestUris.Any(u => u.AbsolutePath.Contains("handle%3Atest-family") || u.AbsolutePath.Contains("handle:test-family")));
    }

    [TestMethod]
    public async Task SubscribeCreatesCustomerAndSubscriptionAndConfirmsPlanPriceStateAndNextBillingDate()
    {
        var client = ClientFor("shopper@example.com");

        var response = await client.PostAsync("api/subscriptions", Body(new { planHandle = "eshop-pro" }));

        Assert.AreEqual(HttpStatusCode.Created, response.StatusCode);
        var model = await Read<CreateSubscriptionResponse>(response);
        Assert.IsTrue(model.Created);
        Assert.AreEqual("eshop-pro", model.Subscription.PlanHandle);
        Assert.AreEqual("Pro Plan", model.Subscription.PlanName);
        Assert.AreEqual(29900, model.Subscription.PriceInCents);
        Assert.AreEqual("active", model.Subscription.State);
        Assert.AreEqual(DateTimeOffset.Parse("2027-01-12T10:00:00-05:00"), model.Subscription.NextBillingAt);

        var customerBody = _app.Maxio.CustomerCreateBodies.Single();
        Assert.AreEqual(MaxioSubscriptionBillingService.CustomerReference("shopper@example.com"), (string?)customerBody["reference"]);
        Assert.AreEqual("shopper@example.com", (string?)customerBody["email"]);

        var subscriptionBody = _app.Maxio.SubscriptionCreateBodies.Single();
        Assert.AreEqual("eshop-pro", (string?)subscriptionBody["product_handle"]);
        Assert.AreEqual((int)_app.Maxio.Customers.Single()["id"]!, (int)subscriptionBody["customer_id"]!);
        Assert.AreEqual("remittance", (string?)subscriptionBody["payment_collection_method"]);

        var mine = await Read<ListMySubscriptionsResponse>(await client.GetAsync("api/my-subscriptions"));
        Assert.AreEqual(model.Subscription.Id, mine.Subscriptions.Single().Id);
        Assert.IsTrue(mine.IsComplete);
    }

    [TestMethod]
    public async Task StatementsArchitectureSiteGetsInvoiceCollection()
    {
        _app.Maxio.RelationshipInvoicingEnabled = false;

        var response = await ClientFor("statements@example.com").PostAsync("api/subscriptions", Body(new { planHandle = "basic-plan" }));

        Assert.AreEqual(HttpStatusCode.Created, response.StatusCode);
        Assert.AreEqual("invoice", (string?)_app.Maxio.SubscriptionCreateBodies.Single()["payment_collection_method"]);
    }

    [TestMethod]
    public async Task UnknownInvoicingArchitectureIsNeverGuessed()
    {
        _app.Maxio.RelationshipInvoicingEnabled = null;

        var response = await ClientFor("unknown-arch@example.com").PostAsync("api/subscriptions", Body(new { planHandle = "basic-plan" }));

        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.AreEqual(0, _app.Maxio.CountRequests("POST"));
    }

    [TestMethod]
    public async Task RepeatedAndConcurrentSubscribesConvergeOnOneSubscription()
    {
        _app.Maxio.SubscriptionCreateDelay = TimeSpan.FromMilliseconds(300);
        var client = ClientFor("double-click@example.com");

        var responses = await Task.WhenAll(Enumerable.Range(0, 5)
            .Select(_ => client.PostAsync("api/subscriptions", Body(new { planHandle = "eshop-pro" }))));
        var again = await client.PostAsync("api/subscriptions", Body(new { planHandle = "eshop-pro" }));

        var all = responses.Append(again).ToArray();
        Assert.IsTrue(all.All(r => r.StatusCode is HttpStatusCode.Created or HttpStatusCode.OK));
        Assert.AreEqual(1, all.Count(r => r.StatusCode == HttpStatusCode.Created));
        var ids = (await Task.WhenAll(all.Select(Read<CreateSubscriptionResponse>))).Select(m => m.Subscription.Id).Distinct().ToArray();
        Assert.AreEqual(1, ids.Length);
        Assert.AreEqual(1, _app.Maxio.Customers.Count);
        Assert.AreEqual(1, _app.Maxio.Subscriptions.Count);
        Assert.AreEqual(1, _app.Maxio.CountRequests("POST /customers.json"));
        Assert.AreEqual(1, _app.Maxio.CountRequests("POST /subscriptions.json"));
        Assert.AreEqual(0, _app.Services.GetRequiredService<KeyedTurns>().TrackedKeyCount, "no turn outlives its request");
    }

    [TestMethod]
    public async Task ConnectionDroppedAfterMaxioCreatedTheSubscriptionIsAnsweredWithTheSubscription()
    {
        _app.Maxio.DropConnectionAfterSubscriptionCreate = 1;

        var response = await ClientFor("dropped@example.com").PostAsync("api/subscriptions", Body(new { planHandle = "basic-plan" }));

        Assert.IsTrue(response.StatusCode is HttpStatusCode.Created or HttpStatusCode.OK, $"got {response.StatusCode}");
        var model = await Read<CreateSubscriptionResponse>(response);
        Assert.AreEqual("basic-plan", model.Subscription.PlanHandle);
        Assert.AreEqual(1, _app.Maxio.Subscriptions.Count);
        Assert.AreEqual(1, _app.Maxio.CountRequests("POST /subscriptions.json"), "the POST is never resent");
    }

    [TestMethod]
    public async Task CustomerReferenceTakenByAConcurrentWriterConvergesOnThatCustomer()
    {
        const string user = "raced@example.com";
        var existing = _app.Maxio.SeedCustomer(MaxioSubscriptionBillingService.CustomerReference(user));
        _app.Maxio.HideCustomerOnLookups = 1; // the first find misses; the create is refused as taken; the re-find sees it

        var response = await ClientFor(user).PostAsync("api/subscriptions", Body(new { planHandle = "eshop-pro" }));

        Assert.AreEqual(HttpStatusCode.Created, response.StatusCode);
        Assert.AreEqual(1, _app.Maxio.Customers.Count);
        Assert.AreEqual((int)existing["id"]!, (int)_app.Maxio.SubscriptionCreateBodies.Single()["customer_id"]!);
    }

    [TestMethod]
    public async Task PlanOutsideTheCatalogIsRejectedBeforeAnyWrite()
    {
        var client = ClientFor("bad-plan@example.com");

        var unknown = await client.PostAsync("api/subscriptions", Body(new { planHandle = "api-call" }));
        var archived = await client.PostAsync("api/subscriptions", Body(new { planHandle = "old-plan" }));
        var missing = await client.PostAsync("api/subscriptions", Body(new { }));

        Assert.AreEqual(HttpStatusCode.BadRequest, unknown.StatusCode);
        Assert.AreEqual(HttpStatusCode.BadRequest, archived.StatusCode);
        Assert.AreEqual(HttpStatusCode.BadRequest, missing.StatusCode);
        Assert.AreEqual(0, _app.Maxio.CountRequests("POST"));
    }

    [TestMethod]
    public async Task DifferentPlanWhileSubscribedIsAConflictCarryingTheExistingSubscription()
    {
        var client = ClientFor("upgrader@example.com");
        await client.PostAsync("api/subscriptions", Body(new { planHandle = "basic-plan" }));

        var response = await client.PostAsync("api/subscriptions", Body(new { planHandle = "eshop-pro" }));

        Assert.AreEqual(HttpStatusCode.Conflict, response.StatusCode);
        var error = await Read<BillingErrorResponse>(response);
        Assert.AreEqual("basic-plan", error.ExistingSubscription!.PlanHandle);
        Assert.AreEqual(1, _app.Maxio.Subscriptions.Count);
    }

    [TestMethod]
    public async Task MaxioValidationRefusalIsReturnedAs422WithItsReasons()
    {
        _app.Maxio.RejectSubscriptionCreateWith = new[] { "No payment method was on file for the $299.00 balance" };

        var response = await ClientFor("refused@example.com").PostAsync("api/subscriptions", Body(new { planHandle = "eshop-pro" }));

        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        var error = await Read<BillingErrorResponse>(response);
        CollectionAssert.AreEqual(new[] { "No payment method was on file for the $299.00 balance" }, error.Errors.ToArray());
    }

    [TestMethod]
    public async Task MaxioServerErrorOnCreateIsServiceUnavailableAndNotResent()
    {
        _app.Maxio.SubscriptionCreateStatus = HttpStatusCode.InternalServerError;

        var response = await ClientFor("server-error@example.com").PostAsync("api/subscriptions", Body(new { planHandle = "eshop-pro" }));

        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.AreEqual(1, _app.Maxio.CountRequests("POST /subscriptions.json"));
        StringAssert.DoesNotMatch(await response.Content.ReadAsStringAsync(), new System.Text.RegularExpressions.Regex("chargify|Exception"));
    }

    [TestMethod]
    public async Task MySubscriptionsForAShopperWithoutACustomerIsEmptyAndWritesNothing()
    {
        var response = await ClientFor("new-shopper@example.com").GetAsync("api/my-subscriptions");

        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        var model = await Read<ListMySubscriptionsResponse>(response);
        Assert.AreEqual(0, model.Subscriptions.Count);
        Assert.AreEqual(0, _app.Maxio.CountRequests("POST"));
    }

    [TestMethod]
    public async Task MisconfiguredProductFamilyIsABadGatewayWithoutLeakingDetails()
    {
        _app.Maxio.FamilyHandle = "some-other-family";

        var response = await ClientFor("misconfig@example.com").GetAsync("api/subscription-plans");

        Assert.AreEqual(HttpStatusCode.BadGateway, response.StatusCode);
        StringAssert.DoesNotMatch(await response.Content.ReadAsStringAsync(), new System.Text.RegularExpressions.Regex("test-family|chargify"));
    }
}
