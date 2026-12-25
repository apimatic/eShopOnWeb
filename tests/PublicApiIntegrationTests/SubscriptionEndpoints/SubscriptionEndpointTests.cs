using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.eShopWeb.ApplicationCore.Constants;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class SubscriptionEndpointTests
{
    private const string PlansPath = "/api/subscription-plans";
    private const string SubscribePath = "/api/subscriptions";
    private const string AccountPath = "/api/my-subscriptions";
    private const string Shopper = "demouser@microsoft.com";
    private const string OtherShopper = "other-shopper@example.test";

    [TestMethod]
    [DataRow("GET", PlansPath)]
    [DataRow("POST", SubscribePath)]
    [DataRow("GET", AccountPath)]
    public async Task BillingEndpointsRequireBearerToken(string method, string path)
    {
        using var factory = new BillingApiFactory();
        using var client = factory.CreateBillingClient();
        using var request = new HttpRequestMessage(new HttpMethod(method), path);
        if (method == "POST")
        {
            request.Content = JsonContent.Create(new { planHandle = FakeMaxioHandler.Pro.Handle });
        }

        using var response = await client.SendAsync(request);

        await AssertStatusAsync(HttpStatusCode.Unauthorized, response);
        Assert.AreEqual(0, factory.Maxio.Requests, "An anonymous request must not reach Maxio.");
    }

    [TestMethod]
    public async Task ListsPlansCreatesSubscriptionAndReplaysWithoutNewWrites()
    {
        using var factory = new BillingApiFactory();
        using var client = factory.CreateBillingClient();
        await AuthenticateAsync(client, Shopper);

        using var plansResponse = await client.GetAsync(PlansPath);
        await AssertStatusAsync(HttpStatusCode.OK, plansResponse);
        using var plans = await ReadJsonAsync(plansResponse);
        var byHandle = plans.RootElement.EnumerateArray().ToDictionary(p => p.GetProperty("handle").GetString()!);
        Assert.AreEqual(2, byHandle.Count);
        AssertPlan(byHandle[FakeMaxioHandler.Pro.Handle], FakeMaxioHandler.Pro);
        AssertPlan(byHandle[FakeMaxioHandler.Basic.Handle], FakeMaxioHandler.Basic);

        using var created = await SubscribeAsync(client, FakeMaxioHandler.Pro.Handle);
        await AssertStatusAsync(HttpStatusCode.Created, created);
        int createdId = await ReadSubscriptionAsync(created, FakeMaxioHandler.Pro);

        using var replay = await SubscribeAsync(client, FakeMaxioHandler.Pro.Handle);
        await AssertStatusAsync(HttpStatusCode.OK, replay);
        Assert.AreEqual(createdId, await ReadSubscriptionAsync(replay, FakeMaxioHandler.Pro));

        await AssertAccountSubscriptionAsync(client, FakeMaxioHandler.Pro, createdId);
        Assert.AreEqual(1, factory.Maxio.CustomerPosts);
        Assert.AreEqual(1, factory.Maxio.SubscriptionPosts);
    }

    [TestMethod]
    public async Task ConcurrentPostsCreateOnlyOneSubscription()
    {
        using var factory = new BillingApiFactory(new FakeMaxioHandler(holdFirstSubscriptionPost: true));
        using var client = factory.CreateBillingClient();
        await AuthenticateAsync(client, Shopper);

        var first = SubscribeAsync(client, FakeMaxioHandler.Pro.Handle);
        Task<HttpResponseMessage> concurrent;
        try
        {
            // Start the second request while the first provider write is still in flight.
            await factory.Maxio.FirstSubscriptionPost.WaitAsync(TimeSpan.FromSeconds(10));
            concurrent = SubscribeAsync(client, FakeMaxioHandler.Pro.Handle);
            // Allow a pending response without requiring it: an implementation can also serialize, then replay.
            await Task.WhenAny(concurrent, Task.Delay(TimeSpan.FromSeconds(1)));
        }
        finally
        {
            factory.Maxio.ReleaseFirstSubscriptionPost();
        }

        using var created = await first;
        await AssertStatusAsync(HttpStatusCode.Created, created);
        int createdId = await ReadSubscriptionAsync(created, FakeMaxioHandler.Pro);

        using var second = await concurrent;
        if (second.StatusCode != HttpStatusCode.Conflict)
        {
            await AssertStatusAsync(HttpStatusCode.OK, second);
            Assert.AreEqual(createdId, await ReadSubscriptionAsync(second, FakeMaxioHandler.Pro));
        }

        using var replay = await SubscribeAsync(client, FakeMaxioHandler.Pro.Handle);
        await AssertStatusAsync(HttpStatusCode.OK, replay);
        Assert.AreEqual(createdId, await ReadSubscriptionAsync(replay, FakeMaxioHandler.Pro));
        await AssertAccountSubscriptionAsync(client, FakeMaxioHandler.Pro, createdId);
        Assert.AreEqual(1, factory.Maxio.CustomerPosts);
        Assert.AreEqual(1, factory.Maxio.SubscriptionPosts);
    }

    [TestMethod]
    public async Task RejectsUnknownAndOutOfFamilyHandlesWithoutProviderWrites()
    {
        using var factory = new BillingApiFactory();
        using var client = factory.CreateBillingClient();
        await AuthenticateAsync(client, Shopper);

        using var unknown = await SubscribeAsync(client, "nonexistent-plan");
        await AssertStatusAsync(HttpStatusCode.NotFound, unknown);
        using var outside = await SubscribeAsync(client, FakeMaxioHandler.OutsideFamily.Handle);
        await AssertStatusAsync(HttpStatusCode.NotFound, outside);

        Assert.AreEqual(0, factory.Maxio.CustomerPosts);
        Assert.AreEqual(0, factory.Maxio.SubscriptionPosts);
    }

    [TestMethod]
    public async Task ShopperCanOnlySeeTheirOwnSubscriptions()
    {
        using var factory = new BillingApiFactory();
        using var firstShopper = factory.CreateBillingClient();
        using var secondShopper = factory.CreateBillingClient();
        using (var scope = factory.Services.CreateScope())
        {
            var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
            var result = await users.CreateAsync(new ApplicationUser { UserName = OtherShopper, Email = OtherShopper },
                AuthorizationConstants.DEFAULT_PASSWORD);
            Assert.IsTrue(result.Succeeded, string.Join(", ", result.Errors.Select(e => e.Description)));
        }
        await AuthenticateAsync(firstShopper, Shopper);
        await AuthenticateAsync(secondShopper, OtherShopper);

        using var first = await SubscribeAsync(firstShopper, FakeMaxioHandler.Basic.Handle);
        await AssertStatusAsync(HttpStatusCode.Created, first);
        int firstId = await ReadSubscriptionAsync(first, FakeMaxioHandler.Basic);

        using var empty = await secondShopper.GetAsync(AccountPath);
        await AssertStatusAsync(HttpStatusCode.OK, empty);
        using var emptyAccount = await ReadJsonAsync(empty);
        Assert.AreEqual(0, emptyAccount.RootElement.GetArrayLength());

        // The same plan for a different shopper is a new subscription, not a replay.
        using var second = await SubscribeAsync(secondShopper, FakeMaxioHandler.Basic.Handle);
        await AssertStatusAsync(HttpStatusCode.Created, second);
        int secondId = await ReadSubscriptionAsync(second, FakeMaxioHandler.Basic);
        Assert.AreNotEqual(firstId, secondId);

        await AssertAccountSubscriptionAsync(firstShopper, FakeMaxioHandler.Basic, firstId);
        await AssertAccountSubscriptionAsync(secondShopper, FakeMaxioHandler.Basic, secondId);
        Assert.AreEqual(2, factory.Maxio.CustomerPosts);
        Assert.AreEqual(2, factory.Maxio.SubscriptionPosts);
    }

    [TestMethod]
    public async Task RecoversCommittedSubscriptionAfterAmbiguousProviderWrite()
    {
        using var factory = new BillingApiFactory(new FakeMaxioHandler(loseFirstSubscriptionResponse: true));
        using var client = factory.CreateBillingClient();
        await AuthenticateAsync(client, Shopper);

        using var lost = await SubscribeAsync(client, FakeMaxioHandler.Pro.Handle);
        await AssertStatusAsync(HttpStatusCode.ServiceUnavailable, lost);
        Assert.AreEqual(1, factory.Maxio.SubscriptionPosts);

        using var stillPending = await SubscribeAsync(client, FakeMaxioHandler.Pro.Handle);
        await AssertStatusAsync(HttpStatusCode.Conflict, stillPending);
        Assert.AreEqual(1, factory.Maxio.SubscriptionPosts, "An unknown write must not be attempted again.");

        factory.Maxio.PublishSubscriptions();
        using var recovered = await SubscribeAsync(client, FakeMaxioHandler.Pro.Handle);
        await AssertStatusAsync(HttpStatusCode.OK, recovered);
        int id = await ReadSubscriptionAsync(recovered, FakeMaxioHandler.Pro);

        await AssertAccountSubscriptionAsync(client, FakeMaxioHandler.Pro, id);
        Assert.AreEqual(1, factory.Maxio.CustomerPosts);
        Assert.AreEqual(1, factory.Maxio.SubscriptionPosts);
    }

    private static async Task AuthenticateAsync(HttpClient client, string username)
    {
        using var response = await client.PostAsJsonAsync("/api/authenticate",
            new { username, password = AuthorizationConstants.DEFAULT_PASSWORD });
        await AssertStatusAsync(HttpStatusCode.OK, response);
        using var json = await ReadJsonAsync(response);
        Assert.IsTrue(json.RootElement.GetProperty("result").GetBoolean(), $"Failed to authenticate {username}.");
        string? token = json.RootElement.GetProperty("token").GetString();
        Assert.IsFalse(string.IsNullOrWhiteSpace(token));
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
    }

    private static Task<HttpResponseMessage> SubscribeAsync(HttpClient client, string planHandle) =>
        client.PostAsJsonAsync(SubscribePath, new { planHandle });

    private static async Task AssertStatusAsync(HttpStatusCode expected, HttpResponseMessage response) =>
        Assert.AreEqual(expected, response.StatusCode, await response.Content.ReadAsStringAsync());

    private static async Task<JsonDocument> ReadJsonAsync(HttpResponseMessage response) =>
        JsonDocument.Parse(await response.Content.ReadAsStringAsync());

    private static async Task<int> ReadSubscriptionAsync(HttpResponseMessage response, FakeMaxioHandler.Plan plan)
    {
        using var json = await ReadJsonAsync(response);
        return AssertSubscription(json.RootElement, plan);
    }

    private static async Task AssertAccountSubscriptionAsync(HttpClient client, FakeMaxioHandler.Plan plan, int expectedId)
    {
        using var response = await client.GetAsync(AccountPath);
        await AssertStatusAsync(HttpStatusCode.OK, response);
        using var json = await ReadJsonAsync(response);
        Assert.AreEqual(1, json.RootElement.GetArrayLength());
        Assert.AreEqual(expectedId, AssertSubscription(json.RootElement[0], plan));
    }

    private static void AssertPlan(JsonElement json, FakeMaxioHandler.Plan plan)
    {
        Assert.AreEqual(plan.Handle, json.GetProperty("handle").GetString());
        Assert.AreEqual(plan.Name, json.GetProperty("name").GetString());
        Assert.AreEqual(plan.PriceInCents, json.GetProperty("priceInCents").GetInt32());
        Assert.AreEqual(FakeMaxioHandler.Currency, json.GetProperty("currency").GetString());
        Assert.AreEqual(plan.Interval, json.GetProperty("interval").GetInt32());
        Assert.AreEqual(plan.IntervalUnit, json.GetProperty("intervalUnit").GetString());
    }

    private static int AssertSubscription(JsonElement json, FakeMaxioHandler.Plan plan)
    {
        Assert.AreEqual(plan.Handle, json.GetProperty("planHandle").GetString());
        Assert.AreEqual(plan.Name, json.GetProperty("planName").GetString());
        Assert.AreEqual(plan.SubscriptionPriceInCents, json.GetProperty("priceInCents").GetInt32());
        Assert.AreEqual("active", json.GetProperty("state").GetString());
        Assert.AreEqual(FakeMaxioHandler.Currency, json.GetProperty("currency").GetString());
        Assert.AreEqual(FakeMaxioHandler.NextBillingDate, json.GetProperty("nextBillingDate").GetDateTimeOffset());
        int id = json.GetProperty("id").GetInt32();
        Assert.IsTrue(id > 0);
        return id;
    }

    private sealed class BillingApiFactory : WebApplicationFactory<Program>
    {
        public BillingApiFactory(FakeMaxioHandler? maxio = null) => Maxio = maxio ?? new FakeMaxioHandler();

        public FakeMaxioHandler Maxio { get; }

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseEnvironment("Development");
            builder.ConfigureAppConfiguration((_, configuration) => configuration.AddInMemoryCollection(
                new Dictionary<string, string?>
                {
                    ["UseOnlyInMemoryDatabase"] = "true",
                    ["Maxio:ApiKey"] = FakeMaxioHandler.ApiKey,
                    ["Maxio:Subdomain"] = "unused-test-subdomain",
                    ["Maxio:ProductFamilyHandle"] = FakeMaxioHandler.FamilyHandle,
                    ["Maxio:BaseUrl"] = FakeMaxioHandler.BaseUrl
                }));
            builder.ConfigureTestServices(services =>
            {
                // Keep Identity users and enrollment reservations local to this test host.
                var databaseRoot = new InMemoryDatabaseRoot();
                services.RemoveAll<DbContextOptions<AppIdentityDbContext>>();
                services.AddScoped(_ => new DbContextOptionsBuilder<AppIdentityDbContext>()
                    .UseInMemoryDatabase("BillingTestIdentity", databaseRoot).Options);
                services.RemoveAll<DbContextOptions<CatalogContext>>();
                services.AddScoped(_ => new DbContextOptionsBuilder<CatalogContext>()
                    .UseInMemoryDatabase("BillingTestCatalog", databaseRoot).Options);
                services.AddHttpClient("Maxio").ConfigurePrimaryHttpMessageHandler(() => Maxio);
            });
        }

        public HttpClient CreateBillingClient() => CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://localhost"),
            AllowAutoRedirect = false,
            HandleCookies = false
        });
    }
}
