using System;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.eShopWeb.PublicApi.Billing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class SubscriptionEndpointsTest
{
    private const string DemoReference = "demouser@microsoft.com";
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    private static (WebApplicationFactory<Program> Factory, HttpClient Client) Start(FakeMaxio fake, string? token = null)
    {
        var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(b => b.ConfigureTestServices(services =>
            services.AddHttpClient(MaxioAdvancedBilling.ServiceCollectionExtensions.HttpClientName)
                .ConfigurePrimaryHttpMessageHandler(() => fake)));
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", token ?? ApiTokenHelper.GetNormalUserToken());
        return (factory, client);
    }

    private static Task<HttpResponseMessage> Subscribe(HttpClient client, string plan) =>
        client.PostAsJsonAsync("api/subscriptions", new { planHandle = plan });

    private static async Task<SubscriptionSummary> ReadSubscription(HttpResponseMessage response)
    {
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return doc.RootElement.GetProperty("subscription").Deserialize<SubscriptionSummary>(Web)!;
    }

    [TestMethod]
    public async Task EndpointsRequireAToken()
    {
        var (factory, client) = Start(new FakeMaxio());
        using var _ = factory;
        client.DefaultRequestHeaders.Authorization = null;

        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.GetAsync("api/subscription-plans")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.GetAsync("api/my-subscriptions")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await Subscribe(client, "eshop-pro")).StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, (await client.PostAsync("api/subscriptions/1/cancel", null)).StatusCode);
    }

    [TestMethod]
    public async Task ListsOnlyTheConfiguredFamilysPlans()
    {
        var (factory, client) = Start(new FakeMaxio());
        using var _ = factory;

        var response = await client.GetAsync("api/subscription-plans");

        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var handles = doc.RootElement.GetProperty("plans").EnumerateArray().Select(p => p.GetProperty("handle").GetString()).ToList();
        CollectionAssert.AreEquivalent(new[] { "eshop-pro", "basic-plan" }, handles);
        Assert.IsTrue(doc.RootElement.GetProperty("isComplete").GetBoolean());
    }

    [TestMethod]
    public async Task SubscribeCreatesCustomerAndActiveSubscriptionWithInvoiceCollection()
    {
        var fake = new FakeMaxio();
        var (factory, client) = Start(fake);
        using var _ = factory;

        var response = await Subscribe(client, "eshop-pro");

        Assert.AreEqual(HttpStatusCode.Created, response.StatusCode);
        var sub = await ReadSubscription(response);
        Assert.AreEqual("eshop-pro", sub.PlanHandle);
        Assert.AreEqual("active", sub.State);
        Assert.AreEqual(29900, sub.PriceInCents);
        Assert.IsNotNull(sub.NextBillingAt);
        Assert.AreEqual(1, fake.CreateCustomerCalls);
        Assert.AreEqual(DemoReference, fake.Customers.Single().Value.Reference);
        StringAssert.Contains(fake.CreateSubscriptionBodies.Single(), "\"payment_collection_method\":\"remittance\"");

        var mine = await client.GetFromJsonAsync<JsonElement>("api/my-subscriptions");
        Assert.AreEqual(sub.Id, mine.GetProperty("subscriptions")[0].GetProperty("id").GetInt32());
    }

    [TestMethod]
    public async Task SubscribeUsesInvoiceCollectionOnStatementSites()
    {
        var fake = new FakeMaxio { RelationshipInvoicing = false };
        var (factory, client) = Start(fake);
        using var _ = factory;

        Assert.AreEqual(HttpStatusCode.Created, (await Subscribe(client, "basic-plan")).StatusCode);
        StringAssert.Contains(fake.CreateSubscriptionBodies.Single(), "\"payment_collection_method\":\"invoice\"");
    }

    [TestMethod]
    public async Task ConcurrentDoubleSubscribeCreatesOneSubscriptionAndBothSucceed()
    {
        var fake = new FakeMaxio { WriteDelay = TimeSpan.FromMilliseconds(300) };
        var (factory, client) = Start(fake);
        using var _ = factory;

        var responses = await Task.WhenAll(Subscribe(client, "eshop-pro"), Subscribe(client, "eshop-pro"));
        var third = await Subscribe(client, "eshop-pro");

        CollectionAssert.AreEquivalent(new[] { HttpStatusCode.Created, HttpStatusCode.OK },
            responses.Select(r => r.StatusCode).ToArray());
        Assert.AreEqual(HttpStatusCode.OK, third.StatusCode);
        Assert.AreEqual(1, fake.CreateCustomerCalls);
        Assert.AreEqual(1, fake.CreateSubscriptionCalls);
        Assert.AreEqual(1, fake.Subscriptions.Count);
        var ids = (await Task.WhenAll(responses.Append(third).Select(ReadSubscription))).Select(s => s.Id).Distinct();
        Assert.AreEqual(1, ids.Count());
    }

    [TestMethod]
    public async Task SubscribeWhoseConnectionDropsAfterMaxioActedReturnsTheSubscription()
    {
        var fake = new FakeMaxio();
        fake.AfterApply = (req, call) => req.Method == HttpMethod.Post && req.RequestUri!.AbsolutePath == "/subscriptions.json"
            ? throw new HttpRequestException("connection reset after the write landed")
            : null;
        var (factory, client) = Start(fake);
        using var _ = factory;

        var response = await Subscribe(client, "eshop-pro");

        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);   // settled by re-find, not reported as failed
        Assert.AreEqual("eshop-pro", (await ReadSubscription(response)).PlanHandle);
        Assert.AreEqual(1, fake.CreateSubscriptionCalls);           // a POST is never blindly resent
        Assert.AreEqual(1, fake.Subscriptions.Count);
    }

    [TestMethod]
    public async Task ExistingMaxioCustomerIsReusedByReference()
    {
        var fake = new FakeMaxio();
        fake.SeedCustomer(DemoReference, DemoReference);
        var (factory, client) = Start(fake);
        using var _ = factory;

        Assert.AreEqual(HttpStatusCode.Created, (await Subscribe(client, "basic-plan")).StatusCode);
        Assert.AreEqual(0, fake.CreateCustomerCalls);
        Assert.AreEqual(1, fake.Customers.Count);
    }

    [TestMethod]
    public async Task SubscribeToAPlanOutsideTheFamilyIsRefusedWithoutAWrite()
    {
        var fake = new FakeMaxio();
        var (factory, client) = Start(fake);
        using var _ = factory;

        var unknown = await Subscribe(client, "no-such-plan");
        var otherFamily = await Subscribe(client, "other-shop-plan");
        var missing = await client.PostAsJsonAsync("api/subscriptions", new { });

        Assert.AreEqual(HttpStatusCode.BadRequest, unknown.StatusCode);
        Assert.AreEqual(HttpStatusCode.BadRequest, otherFamily.StatusCode);
        Assert.AreEqual(HttpStatusCode.BadRequest, missing.StatusCode);
        Assert.AreEqual(0, fake.CreateSubscriptionCalls);
        Assert.AreEqual(0, fake.CreateCustomerCalls);
    }

    [TestMethod]
    public async Task SwitchMovesTheSubscriptionAndARepeatIsASuccess()
    {
        var fake = new FakeMaxio();
        var customer = fake.SeedCustomer(DemoReference, DemoReference);
        var id = fake.SeedSubscription(customer, "eshop-pro");
        var (factory, client) = Start(fake);
        using var _ = factory;

        var first = await client.PostAsJsonAsync($"api/subscriptions/{id}/switch", new { planHandle = "basic-plan" });
        var repeat = await client.PostAsJsonAsync($"api/subscriptions/{id}/switch", new { planHandle = "basic-plan" });

        Assert.AreEqual(HttpStatusCode.OK, first.StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, repeat.StatusCode);
        Assert.AreEqual("basic-plan", (await ReadSubscription(first)).PlanHandle);
        Assert.AreEqual("basic-plan", fake.Subscriptions[id].Handle);
        Assert.AreEqual(1, fake.MigrateCalls);
    }

    [TestMethod]
    public async Task SwitchOfACanceledSubscriptionIsAConflict()
    {
        var fake = new FakeMaxio();
        var customer = fake.SeedCustomer(DemoReference, DemoReference);
        var id = fake.SeedSubscription(customer, "eshop-pro", state: "canceled");
        var (factory, client) = Start(fake);
        using var _ = factory;

        var response = await client.PostAsJsonAsync($"api/subscriptions/{id}/switch", new { planHandle = "basic-plan" });

        Assert.AreEqual(HttpStatusCode.Conflict, response.StatusCode);
        Assert.AreEqual(0, fake.MigrateCalls);
    }

    [TestMethod]
    public async Task CancelEndsTheSubscriptionAndARepeatIsASuccess()
    {
        var fake = new FakeMaxio();
        var customer = fake.SeedCustomer(DemoReference, DemoReference);
        var id = fake.SeedSubscription(customer, "eshop-pro");
        var (factory, client) = Start(fake);
        using var _ = factory;

        var responses = await Task.WhenAll(
            client.PostAsync($"api/subscriptions/{id}/cancel", null),
            client.PostAsync($"api/subscriptions/{id}/cancel", null));
        var repeat = await client.PostAsync($"api/subscriptions/{id}/cancel", null);

        Assert.IsTrue(responses.Append(repeat).All(r => r.StatusCode == HttpStatusCode.OK));
        Assert.AreEqual("canceled", (await ReadSubscription(repeat)).State);
        Assert.IsFalse((await ReadSubscription(repeat)).IsActive);
        Assert.AreEqual(1, fake.CancelCalls);
    }

    [TestMethod]
    public async Task CancelThatMaxioAppliedButAnswered503IsASuccess()
    {
        // The SDK resends a DELETE on 503; the resend meets "already canceled" (422), which the re-find settles.
        var fake = new FakeMaxio();
        var customer = fake.SeedCustomer(DemoReference, DemoReference);
        var id = fake.SeedSubscription(customer, "eshop-pro");
        fake.AfterApply = (req, call) => req.Method == HttpMethod.Delete && call == 1
            ? FakeMaxio.Json(503, new System.Text.Json.Nodes.JsonObject { ["errors"] = new System.Text.Json.Nodes.JsonArray("busy") })
            : null;
        var (factory, client) = Start(fake);
        using var _ = factory;

        var response = await client.PostAsync($"api/subscriptions/{id}/cancel", null);

        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        Assert.AreEqual("canceled", (await ReadSubscription(response)).State);
        Assert.AreEqual("canceled", fake.Subscriptions[id].State);
    }

    [TestMethod]
    public async Task AnotherShoppersSubscriptionIsNotFound()
    {
        var fake = new FakeMaxio();
        var admin = fake.SeedCustomer("admin@microsoft.com", "admin@microsoft.com");
        var adminSub = fake.SeedSubscription(admin, "eshop-pro");
        fake.SeedCustomer(DemoReference, DemoReference);
        var (factory, client) = Start(fake);
        using var _ = factory;

        var cancel = await client.PostAsync($"api/subscriptions/{adminSub}/cancel", null);
        var change = await client.PostAsJsonAsync($"api/subscriptions/{adminSub}/switch", new { planHandle = "basic-plan" });

        Assert.AreEqual(HttpStatusCode.NotFound, cancel.StatusCode);
        Assert.AreEqual(HttpStatusCode.NotFound, change.StatusCode);
        Assert.AreEqual(0, fake.CancelCalls);
        Assert.AreEqual(0, fake.MigrateCalls);
        Assert.AreEqual("active", fake.Subscriptions[adminSub].State);
    }

    [TestMethod]
    public async Task MySubscriptionsIsEmptyAndCreatesNothingForANewShopper()
    {
        var fake = new FakeMaxio();
        var (factory, client) = Start(fake);
        using var _ = factory;

        var mine = await client.GetFromJsonAsync<JsonElement>("api/my-subscriptions");

        Assert.AreEqual(0, mine.GetProperty("subscriptions").GetArrayLength());
        Assert.AreEqual(0, fake.CreateCustomerCalls);
    }

    [TestMethod]
    public async Task ProviderRefusalIsPassedOnAs422WithoutLeakingInternals()
    {
        var fake = new FakeMaxio();
        // The fake applies the write before AfterApply runs, so drop it again to model a genuine refusal.
        fake.AfterApply = (req, call) =>
        {
            if (req.Method != HttpMethod.Post || req.RequestUri!.AbsolutePath != "/subscriptions.json") return null;
            fake.Subscriptions.Clear();
            return FakeMaxio.Json(422, new System.Text.Json.Nodes.JsonObject { ["errors"] = new System.Text.Json.Nodes.JsonArray("Card declined") });
        };
        var (factory, client) = Start(fake);
        using var _ = factory;

        var response = await Subscribe(client, "eshop-pro");
        var text = await response.Content.ReadAsStringAsync();

        Assert.AreEqual((HttpStatusCode)422, response.StatusCode);
        StringAssert.Contains(text, "Card declined");
        Assert.IsFalse(text.Contains("maxio.test.invalid"), "the provider URL must not leak");
        Assert.IsFalse(text.Contains("Exception"), "SDK exception text must not leak");
    }

    [TestMethod]
    public async Task UnreachableProviderIsA502()
    {
        var fake = new FakeMaxio();
        fake.AfterApply = (req, call) => throw new HttpRequestException("no route to host");
        var (factory, client) = Start(fake);
        using var _ = factory;

        var response = await client.GetAsync("api/subscription-plans");

        Assert.AreEqual(HttpStatusCode.BadGateway, response.StatusCode);
    }
}
