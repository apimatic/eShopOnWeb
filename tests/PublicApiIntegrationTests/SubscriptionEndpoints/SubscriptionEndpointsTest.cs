using System;
using System.Collections.Generic;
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
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using static PublicApiIntegrationTests.ApiTokenHelper;
using static PublicApiIntegrationTests.SubscriptionEndpoints.MaxioHttpStub;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class SubscriptionEndpointsTest
{
    private const string PlansRoute = "/api/subscription-plans";
    private const string EnrollRoute = "/api/subscriptions";
    private const string MySubscriptionsRoute = "/api/my-subscriptions";

    [TestMethod]
    public async Task ListsEligiblePlansAndEnrollsThenReplaysWithProviderBillingDetails()
    {
        using var provider = new MaxioHttpStub();
        using var factory = new BillingFactory(provider);
        using var client = await SignInAsync(factory, DemoEmail);

        using var browse = await client.GetAsync(PlansRoute);
        var catalog = await ReadJsonAsync(browse, HttpStatusCode.OK);
        Assert.IsTrue(catalog.GetProperty("isComplete").GetBoolean());
        var plans = catalog.GetProperty("plans").EnumerateArray().ToDictionary(p => p.GetProperty("handle").GetString()!);
        CollectionAssert.AreEquivalent(new[] { Pro.Handle, Basic.Handle }, plans.Keys.ToArray());
        AssertPlan(plans[Pro.Handle], Pro);
        AssertPlan(plans[Basic.Handle], Basic);
        Assert.IsTrue(provider.Calls.Any(call => call.Method == HttpMethod.Get && call.Path == "/site.json"));
        var productCall = provider.Calls.Single(call => call.Method == HttpMethod.Get && call.Path == ProductsPath);
        Assert.AreEqual("1", productCall.Query("page"));
        var auth = Convert.ToBase64String(Encoding.ASCII.GetBytes(ApiKey + ":x"));
        Assert.IsTrue(provider.Calls.All(call => call.Authorization == "Basic " + auth), "Expected only fixture credentials on outbound requests.");
        Assert.AreEqual(0, Writes(provider).Length);

        var before = await ReadAccountAsync(client);
        Assert.AreEqual(0, before.GetProperty("subscriptions").GetArrayLength());
        Assert.AreEqual(0, before.GetProperty("pendingPlanHandles").GetArrayLength());

        using var created = await EnrollAsync(client, Pro.Handle);
        AssertProSubscription(await ReadJsonAsync(created, HttpStatusCode.Created));

        using var replay = await EnrollAsync(client, Pro.Handle);
        AssertProSubscription(await ReadJsonAsync(replay, HttpStatusCode.OK));

        var account = await ReadAccountAsync(client);
        AssertProSubscription(account.GetProperty("subscriptions").EnumerateArray().Single());
        Assert.AreEqual(0, account.GetProperty("pendingPlanHandles").GetArrayLength());
        var customer = AssertSingleWrite(provider, CustomerPath).Body.GetProperty("customer");
        Assert.AreEqual(DemoEmail, customer.GetProperty("email").GetString());
        Assert.IsFalse(string.IsNullOrWhiteSpace(customer.GetProperty("first_name").GetString()));
        Assert.IsFalse(string.IsNullOrWhiteSpace(customer.GetProperty("last_name").GetString()));
        var subscription = AssertSingleWrite(provider, SubscriptionPath).Body.GetProperty("subscription");
        Assert.AreEqual(Pro.Handle, subscription.GetProperty("product_handle").GetString());
        Assert.AreEqual(1001, subscription.GetProperty("customer_id").GetInt32());
        foreach (var field in new[] { "components", "payment_profile_attributes", "product_price_point_id", "product_price_point_handle", "customer_attributes" })
        {
            Assert.IsFalse(subscription.TryGetProperty(field, out var value) && value.ValueKind != JsonValueKind.Null,
                $"The enrollment must not set {field}.");
        }
    }

    [TestMethod]
    [DataRow("anonymous")]
    [DataRow("bad-token")]
    [DataRow("cookie-only")]
    public async Task RequiresValidBearerCredentialsOnEveryBillingRoute(string credential)
    {
        using var provider = new MaxioHttpStub();
        using var factory = new BillingFactory(provider);
        using var client = factory.CreateHttpsClient(handleCookies: credential == "cookie-only");
        if (credential == "bad-token")
        {
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "not-a-jwt");
        }
        else if (credential == "cookie-only")
        {
            await AuthenticateAsync(client, DemoEmail, expectCookie: true);
        }

        using var plans = await client.GetAsync(PlansRoute);
        using var enroll = await EnrollAsync(client, Pro.Handle);
        using var account = await client.GetAsync(MySubscriptionsRoute);
        Assert.AreEqual(HttpStatusCode.Unauthorized, plans.StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, enroll.StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, account.StatusCode);
        Assert.AreEqual(0, provider.Calls.Length);
    }

    [TestMethod]
    public async Task MySubscriptionsRejectsOtherUsersAndUnmanagedProviderRecords()
    {
        using var provider = new MaxioHttpStub { IncludeUnownedSubscriptionsInList = true };
        using var factory = new BillingFactory(provider);
        using var demo = await SignInAsync(factory, DemoEmail);
        using var admin = await SignInAsync(factory, AdminEmail);

        using var demoCreate = await EnrollAsync(demo, Pro.Handle);
        var demoId = (await ReadJsonAsync(demoCreate, HttpStatusCode.Created)).GetProperty("id").GetInt32();
        var adminBefore = await ReadAccountAsync(admin);
        Assert.AreEqual(0, adminBefore.GetProperty("subscriptions").GetArrayLength());
        Assert.AreEqual(1, Writes(provider, CustomerPath).Length, "Reading an empty account must not create a customer.");

        using var adminCreate = await EnrollAsync(admin, Pro.Handle);
        var adminId = (await ReadJsonAsync(adminCreate, HttpStatusCode.Created)).GetProperty("id").GetInt32();
        Assert.AreNotEqual(demoId, adminId);
        AssertAccountContainsOnly(await ReadAccountAsync(demo), demoId);
        AssertAccountContainsOnly(await ReadAccountAsync(admin), adminId);

        var customerBodies = Writes(provider, CustomerPath).Select(call => call.Body.GetProperty("customer")).ToArray();
        Assert.AreEqual(2, customerBodies.Length);
        CollectionAssert.AreEquivalent(new[] { DemoEmail, AdminEmail }, customerBodies.Select(body => body.GetProperty("email").GetString()).ToArray());
        Assert.AreNotEqual(customerBodies[0].GetProperty("reference").GetString(), customerBodies[1].GetProperty("reference").GetString());
        var customerIds = Writes(provider, SubscriptionPath).Select(call => call.Body.GetProperty("subscription").GetProperty("customer_id").GetInt32()).ToArray();
        CollectionAssert.AreEquivalent(new[] { 1001, 1002 }, customerIds);
    }

    [TestMethod]
    [DataRow("unknown-plan")]
    [DataRow("archived-membership")]
    [DataRow("card-required")]
    [DataRow("foreign-plan")]
    [DataRow("PRO-MEMBERSHIP")]
    public async Task UnsupportedPlanReturns422BeforeAnyProviderWrite(string handle)
    {
        using var provider = new MaxioHttpStub();
        using var factory = new BillingFactory(provider);
        using var client = await SignInAsync(factory, DemoEmail);

        using var response = await EnrollAsync(client, handle);
        Assert.AreEqual(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        Assert.AreEqual(0, Writes(provider).Length);
    }

    [TestMethod]
    [DataRow(CustomerPath)]
    [DataRow(SubscriptionPath)]
    public async Task ConcurrentSamePlanRequestsDoNotDuplicateEitherWrite(string pausedPath)
    {
        using var provider = new MaxioHttpStub { PauseBeforeCommitPath = pausedPath };
        using var factory = new BillingFactory(provider);
        using var firstClient = await SignInAsync(factory, DemoEmail);
        using var secondClient = factory.CreateHttpsClient();
        secondClient.DefaultRequestHeaders.Authorization = firstClient.DefaultRequestHeaders.Authorization;

        var first = EnrollAsync(firstClient, Pro.Handle);
        try
        {
            await provider.WriteEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            using var duplicate = await EnrollAsync(secondClient, Pro.Handle).WaitAsync(TimeSpan.FromSeconds(10));
            if (pausedPath == CustomerPath)
            {
                // The shared customer is not verified yet, so there is no enrollment to report as pending.
                Assert.AreEqual(HttpStatusCode.ServiceUnavailable, duplicate.StatusCode);
                Assert.AreEqual(0, Writes(provider, SubscriptionPath).Length);
            }
            else
            {
                await AssertPendingAsync(duplicate);
            }
            AssertSingleWrite(provider, pausedPath);
        }
        finally
        {
            provider.ReleaseWrite.TrySetResult(true);
            using var response = await first;
            AssertProSubscription(await ReadJsonAsync(response, HttpStatusCode.Created));
        }

        using var replay = await EnrollAsync(secondClient, Pro.Handle);
        AssertProSubscription(await ReadJsonAsync(replay, HttpStatusCode.OK));
        AssertSingleWrite(provider, CustomerPath);
        AssertSingleWrite(provider, SubscriptionPath);
    }

    [TestMethod]
    public async Task ConcurrentDifferentPlansDoNotCreateTwoCustomersForOneAccount()
    {
        using var provider = new MaxioHttpStub { PauseBeforeCommitPath = CustomerPath };
        using var factory = new BillingFactory(provider);
        using var firstClient = await SignInAsync(factory, DemoEmail);
        using var secondClient = factory.CreateHttpsClient();
        secondClient.DefaultRequestHeaders.Authorization = firstClient.DefaultRequestHeaders.Authorization;

        var first = EnrollAsync(firstClient, Pro.Handle);
        try
        {
            await provider.WriteEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            using var second = await EnrollAsync(secondClient, Basic.Handle).WaitAsync(TimeSpan.FromSeconds(10));
            Assert.AreEqual(HttpStatusCode.ServiceUnavailable, second.StatusCode);
            AssertSingleWrite(provider, CustomerPath);
            Assert.AreEqual(0, Writes(provider, SubscriptionPath).Length, "Enrollment must wait for the verified customer.");
        }
        finally
        {
            provider.ReleaseWrite.TrySetResult(true);
            using var response = await first;
            AssertProSubscription(await ReadJsonAsync(response, HttpStatusCode.Created));
        }

        AssertSingleWrite(provider, CustomerPath);
    }

    [TestMethod]
    [DataRow(CustomerPath, CustomerLookupPath, "customer")]
    [DataRow(SubscriptionPath, SubscriptionLookupPath, "subscription")]
    public async Task CommittedWriteWithDroppedConnectionIsRecoveredByExactReferenceWithoutResend(
        string writePath, string lookupPath, string envelope)
    {
        using var provider = new MaxioHttpStub { DropAfterCommitPath = writePath };
        using var factory = new BillingFactory(provider);
        using var client = await SignInAsync(factory, DemoEmail);

        using var recovered = await EnrollAsync(client, Pro.Handle);
        // Recovering the customer may still lead to a new subscription. Recovering a subscription itself is a replay.
        var expectedStatus = writePath == CustomerPath ? HttpStatusCode.Created : HttpStatusCode.OK;
        AssertProSubscription(await ReadJsonAsync(recovered, expectedStatus));
        AssertExactLookupAfterWrite(provider, writePath, lookupPath, envelope);

        using var replay = await EnrollAsync(client, Pro.Handle);
        AssertProSubscription(await ReadJsonAsync(replay, HttpStatusCode.OK));
        AssertProSubscription((await ReadAccountAsync(client)).GetProperty("subscriptions").EnumerateArray().Single());
        AssertSingleWrite(provider, CustomerPath);
        AssertSingleWrite(provider, SubscriptionPath);
    }

    [TestMethod]
    public async Task LookupMissAfterAmbiguousSubscriptionWriteKeepsClaimPendingAndScopedToOwner()
    {
        using var provider = new MaxioHttpStub { DropAfterCommitPath = SubscriptionPath, HideDroppedSubscription = true };
        using var factory = new BillingFactory(provider);
        using var demo = await SignInAsync(factory, DemoEmail);
        using var admin = await SignInAsync(factory, AdminEmail);

        using var first = await EnrollAsync(demo, Pro.Handle);
        await AssertPendingAsync(first);
        AssertExactLookupAfterWrite(provider, SubscriptionPath, SubscriptionLookupPath, "subscription");
        using var second = await EnrollAsync(demo, Pro.Handle);
        await AssertPendingAsync(second);

        var account = await ReadAccountAsync(demo);
        Assert.AreEqual(0, account.GetProperty("subscriptions").GetArrayLength());
        Assert.AreEqual(Pro.Handle, account.GetProperty("pendingPlanHandles").EnumerateArray().Single().GetString());
        var otherAccount = await ReadAccountAsync(admin);
        Assert.AreEqual(0, otherAccount.GetProperty("subscriptions").GetArrayLength());
        Assert.AreEqual(0, otherAccount.GetProperty("pendingPlanHandles").GetArrayLength());
        AssertSingleWrite(provider, CustomerPath);
        AssertSingleWrite(provider, SubscriptionPath);
    }

    [TestMethod]
    public async Task RepeatedProductPageLeavesCatalogIncompleteAndPreventsEnrollment()
    {
        using var provider = new MaxioHttpStub { RepeatFullProductPage = true };
        using var factory = new BillingFactory(provider);
        using var client = await SignInAsync(factory, DemoEmail);

        using var browse = await client.GetAsync(PlansRoute);
        var catalog = await ReadJsonAsync(browse, HttpStatusCode.OK);
        Assert.IsFalse(catalog.GetProperty("isComplete").GetBoolean());
        Assert.IsTrue(catalog.GetProperty("plans").EnumerateArray().Any(p => p.GetProperty("handle").GetString() == Pro.Handle));
        var pages = provider.Calls.Where(call => call.Path == ProductsPath).Select(call => call.Query("page")).ToArray();
        Assert.IsTrue(pages.Length >= 2, "The stub must see pagination before a repeated page can be detected.");
        Assert.AreEqual("1", pages[0]);
        Assert.AreEqual("2", pages[1]);

        using var enroll = await EnrollAsync(client, Pro.Handle);
        Assert.AreEqual(HttpStatusCode.ServiceUnavailable, enroll.StatusCode);
        Assert.AreEqual(0, Writes(provider).Length);
    }

    [TestMethod]
    public async Task DevelopmentHostRejectsLiveSiteBeforeEnrollment()
    {
        using var provider = new MaxioHttpStub { SiteIsTest = false };
        using var factory = new BillingFactory(provider);
        using var client = await SignInAsync(factory, DemoEmail);

        using var enroll = await EnrollAsync(client, Pro.Handle);
        Assert.AreEqual(HttpStatusCode.BadGateway, enroll.StatusCode);
        Assert.IsTrue(provider.Calls.Any(call => call.Method == HttpMethod.Get && call.Path == "/site.json"));
        Assert.AreEqual(0, Writes(provider).Length);
    }

    private static async Task<HttpClient> SignInAsync(BillingFactory factory, string email)
    {
        var client = factory.CreateHttpsClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", await AuthenticateAsync(client, email));
        return client;
    }

    private static Task<HttpResponseMessage> EnrollAsync(HttpClient client, string planHandle) =>
        client.PostAsJsonAsync(EnrollRoute, new { planHandle });

    private static async Task<JsonElement> ReadAccountAsync(HttpClient client)
    {
        using var response = await client.GetAsync(MySubscriptionsRoute);
        return await ReadJsonAsync(response, HttpStatusCode.OK);
    }

    private static async Task<JsonElement> ReadJsonAsync(HttpResponseMessage response, HttpStatusCode expected)
    {
        Assert.AreEqual(expected, response.StatusCode);
        return await response.Content.ReadFromJsonAsync<JsonElement>();
    }

    private static async Task AssertPendingAsync(HttpResponseMessage response)
    {
        var body = await ReadJsonAsync(response, HttpStatusCode.Accepted);
        Assert.AreEqual("pending", body.GetProperty("status").GetString());
        Assert.AreEqual(Pro.Handle, body.GetProperty("planHandle").GetString());
    }

    private static void AssertPlan(JsonElement plan, Product product)
    {
        Assert.AreEqual(product.Handle, plan.GetProperty("handle").GetString());
        Assert.AreEqual(product.Name, plan.GetProperty("name").GetString());
        Assert.AreEqual(product.PriceInCents, plan.GetProperty("priceInCents").GetInt32());
        Assert.AreEqual("USD", plan.GetProperty("currency").GetString());
        Assert.AreEqual(product.Interval, plan.GetProperty("interval").GetInt32());
        Assert.AreEqual(product.IntervalUnit, plan.GetProperty("intervalUnit").GetString());
    }

    private static void AssertProSubscription(JsonElement subscription)
    {
        Assert.AreEqual(2001, subscription.GetProperty("id").GetInt32());
        Assert.AreEqual(Pro.Handle, subscription.GetProperty("planHandle").GetString());
        Assert.AreEqual(Pro.Name, subscription.GetProperty("planName").GetString());
        Assert.AreEqual(ProEnrollmentPrice, subscription.GetProperty("priceInCents").GetInt32());
        Assert.AreEqual("USD", subscription.GetProperty("currency").GetString());
        Assert.AreEqual("active", subscription.GetProperty("state").GetString());
        Assert.AreEqual(NextBillingDate, subscription.GetProperty("nextBillingDate").GetDateTimeOffset());
    }

    private static void AssertAccountContainsOnly(JsonElement account, int expectedId)
    {
        Assert.AreEqual(expectedId, account.GetProperty("subscriptions").EnumerateArray().Single().GetProperty("id").GetInt32());
        Assert.AreEqual(0, account.GetProperty("pendingPlanHandles").GetArrayLength());
    }

    private static Call[] Writes(MaxioHttpStub provider, string? path = null) => provider.Calls
        .Where(call => call.Method == HttpMethod.Post && (path is null || call.Path == path)).ToArray();

    private static Call AssertSingleWrite(MaxioHttpStub provider, string path)
    {
        var calls = Writes(provider, path);
        Assert.AreEqual(1, calls.Length, $"Expected a single SDK POST to {path}.");
        return calls[0];
    }

    private static void AssertExactLookupAfterWrite(MaxioHttpStub provider, string writePath, string lookupPath, string envelope)
    {
        var write = AssertSingleWrite(provider, writePath);
        var reference = write.Body.GetProperty(envelope).GetProperty("reference").GetString();
        Assert.IsFalse(string.IsNullOrWhiteSpace(reference));
        var calls = provider.Calls;
        var writeIndex = Array.IndexOf(calls, write);
        Assert.IsTrue(calls.Skip(writeIndex + 1).Any(call => call.Method == HttpMethod.Get
            && call.Path == lookupPath && call.Query("reference") == reference), $"Expected a lookup by the exact reference after POST {writePath}.");
    }

    private sealed class BillingFactory(MaxioHttpStub provider) : WebApplicationFactory<Program>
    {
        private static readonly Dictionary<string, string?> Settings = new()
        {
            ["UseOnlyInMemoryDatabase"] = "true",
            ["Maxio:ApiKey"] = ApiKey,
            ["Maxio:Subdomain"] = Subdomain,
            ["Maxio:ProductFamilyHandle"] = Family,
            ["Maxio:BaseUrl"] = BaseUrl
        };

        protected override IHost CreateHost(IHostBuilder builder)
        {
            // Minimal hosting forwards host configuration as startup arguments so settings read before Build() see these values.
            builder.ConfigureHostConfiguration(configuration => configuration.AddInMemoryCollection(Settings));
            return base.CreateHost(builder);
        }

        private readonly string _databaseScope = Guid.NewGuid().ToString("N");

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseEnvironment(Environments.Development);
            builder.ConfigureAppConfiguration((_, configuration) => configuration.AddInMemoryCollection(Settings));
            builder.ConfigureTestServices(services =>
            {
                // A new factory alone does not isolate EF's cached InMemory stores with the same name.
                services.AddScoped(sp => new DbContextOptionsBuilder<CatalogContext>()
                    .UseInMemoryDatabase("BillingCatalog-" + _databaseScope).UseApplicationServiceProvider(sp).Options);
                services.AddScoped(sp => new DbContextOptionsBuilder<AppIdentityDbContext>()
                    .UseInMemoryDatabase("BillingIdentity-" + _databaseScope).UseApplicationServiceProvider(sp).Options);
                services.AddHttpClient(MaxioAdvancedBilling.ServiceCollectionExtensions.HttpClientName)
                    .ConfigurePrimaryHttpMessageHandler(() => provider);
            });
        }

        public HttpClient CreateHttpsClient(bool handleCookies = false) => CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://localhost"),
            AllowAutoRedirect = false,
            HandleCookies = handleCookies
        });
    }
}
