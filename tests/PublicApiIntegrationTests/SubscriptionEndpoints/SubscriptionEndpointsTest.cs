using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Constants;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class SubscriptionEndpointsTest
{
    private const string PlansUrl = "/api/subscription-plans";
    private const string SubscribeUrl = "/api/subscriptions";
    private const string MineUrl = "/api/my-subscriptions";
    private const string Alice = "alice@example.test";
    private const string Bob = "bob@example.test";

    [TestMethod]
    [DataRow("GET", PlansUrl)]
    [DataRow("POST", SubscribeUrl)]
    [DataRow("GET", MineUrl)]
    public async Task RequiresAValidBearerToken(string method, string path)
    {
        using var app = new SubscriptionApiFactory(new FakeMaxioHandler());
        using var client = app.CreateApiClient();

        foreach (var token in new[] { null, "not-a-jwt" })
        {
            using var request = new HttpRequestMessage(new HttpMethod(method), path);
            if (method == "POST")
                request.Content = JsonContent.Create(new { planHandle = FakeMaxioHandler.PrimaryPlan });
            if (token is not null)
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);

            using var response = await client.SendAsync(request);
            Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
            Assert.IsTrue(response.Headers.WwwAuthenticate.Any(value => value.Scheme == "Bearer"));
        }

        Assert.AreEqual(0, app.Maxio.RequestCount);
    }

    [TestMethod]
    public async Task ListsOnlyEligiblePlansIncludingTheAlternate()
    {
        using var app = new SubscriptionApiFactory(new FakeMaxioHandler());
        using var client = await app.SignInShopperAsync(Alice);

        using var response = await client.GetAsync(PlansUrl);
        var body = await ReadResponseAsync<SubscriptionPlansResponse>(response);

        CollectionAssert.AreEqual(new[]
        {
            new SubscriptionPlan(FakeMaxioHandler.PrimaryPlan, "Monthly Membership", "Monthly Membership description", 1200, "USD", 1, "month"),
            new SubscriptionPlan(FakeMaxioHandler.AlternatePlan, "Yearly Membership", "Yearly Membership description", 9000, "USD", 12, "month")
        }, body.Plans.ToArray());
        Assert.IsTrue(response.Headers.CacheControl?.NoStore == true);
    }

    [TestMethod]
    public async Task ListsOnlyTheSignedInShoppersSubscriptions()
    {
        using var app = new SubscriptionApiFactory(new FakeMaxioHandler());
        using var alice = await app.SignInShopperAsync(Alice);
        using var bob = await app.SignInShopperAsync(Bob);

        var aliceSubscription = await SubscribeOkAsync(alice, FakeMaxioHandler.AlternatePlan);
        Assert.AreEqual(FakeMaxioHandler.AlternatePlan, aliceSubscription.PlanHandle);
        Assert.AreEqual(0, (await ListMineAsync(bob)).Length);

        var bobSubscription = await SubscribeOkAsync(bob, FakeMaxioHandler.AlternatePlan);
        Assert.AreNotEqual(aliceSubscription.Id, bobSubscription.Id);
        CollectionAssert.AreEqual(new[] { aliceSubscription }, await ListMineAsync(alice));
        CollectionAssert.AreEqual(new[] { bobSubscription }, await ListMineAsync(bob));
        var attempts = app.Maxio.Attempts;
        Assert.AreEqual(2, attempts.Length);
        Assert.AreNotEqual(attempts[0].CustomerId, attempts[1].CustomerId);
        Assert.AreNotEqual(attempts[0].Reference, attempts[1].Reference);
    }

    [TestMethod]
    [DataRow(null)]
    [DataRow("")]
    [DataRow("starter monthly")]
    [DataRow("starter.monthly")]
    public async Task RejectsInvalidPlanHandlesBeforeCallingMaxio(string? planHandle)
    {
        using var app = new SubscriptionApiFactory(new FakeMaxioHandler());
        using var client = await app.SignInShopperAsync(Alice);

        using var response = await client.PostAsJsonAsync(SubscribeUrl, new { planHandle });

        await AssertProblemAsync(response, HttpStatusCode.BadRequest);
        Assert.AreEqual(0, app.Maxio.RequestCount);
    }

    [TestMethod]
    [DataRow("unknown-plan")]
    [DataRow("archived")]
    [DataRow("other-family")]
    [DataRow("card-required")]
    public async Task CannotSubscribeToAnUnavailablePlan(string planHandle)
    {
        using var app = new SubscriptionApiFactory(new FakeMaxioHandler());
        using var client = await app.SignInShopperAsync(Alice);

        using var response = await client.PostAsJsonAsync(SubscribeUrl, new { planHandle });

        await AssertProblemAsync(response, HttpStatusCode.NotFound);
        Assert.AreEqual(2, app.Maxio.RequestCount); // Site and product reads only.
        Assert.AreEqual(0, app.Maxio.Attempts.Length);
    }

    [TestMethod]
    public async Task ConcurrentDoubleClickAndLaterRetryReturnTheSameSubscription()
    {
        using var app = new SubscriptionApiFactory(new FakeMaxioHandler(overlapSubscriptionWrites: true));
        using var client = await app.SignInShopperAsync(Alice);

        var results = await Task.WhenAll(SubscribeOkAsync(client), SubscribeOkAsync(client));

        var subscription = results[0];
        Assert.IsTrue(subscription.Id > 0);
        Assert.AreEqual(FakeMaxioHandler.PrimaryPlan, subscription.PlanHandle);
        Assert.AreEqual("active", subscription.State);
        Assert.AreEqual(subscription, results[1]);
        Assert.AreEqual(subscription, await SubscribeOkAsync(client));
        CollectionAssert.AreEqual(new[] { subscription }, await ListMineAsync(client));
        var attempts = app.Maxio.Attempts;
        Assert.AreEqual(2, attempts.Length, "Only the overlapping requests should reach the write endpoint.");
        Assert.AreNotEqual(Guid.Empty, attempts[0].Token);
        Assert.AreEqual("invoice", attempts[0].CollectionMethod);
        Assert.AreEqual(attempts[0], attempts[1], "Concurrent writes must use the same Maxio uniqueness token and payload.");
    }

    [TestMethod]
    [DataRow(0, HttpStatusCode.OK, "active")]
    [DataRow(3, HttpStatusCode.Accepted, "pending")]
    public async Task PendingEnrollmentReturnsItsSnapshotIfItDoesNotSettle(int pendingLookups, HttpStatusCode status, string state)
    {
        using var app = new SubscriptionApiFactory(new FakeMaxioHandler(pendingLookupsBeforeActive: pendingLookups));
        using var client = await app.SignInShopperAsync(Alice);

        using var response = await client.PostAsJsonAsync(SubscribeUrl, new { planHandle = FakeMaxioHandler.PrimaryPlan });
        var first = await ReadResponseAsync<ShopperSubscription>(response, status);
        Assert.IsTrue(first.Id > 0);
        Assert.AreEqual(state, first.State);

        var retry = await SubscribeOkAsync(client);
        Assert.AreEqual(first.Id, retry.Id);
        Assert.AreEqual("active", retry.State);
        Assert.AreEqual(1, app.Maxio.Attempts.Length);
    }

    [TestMethod]
    [DataRow(HttpStatusCode.Conflict, true)]
    [DataRow(HttpStatusCode.ServiceUnavailable, true)]
    [DataRow(HttpStatusCode.UnprocessableEntity, false)]
    public async Task RetriesReuseAmbiguousTokensButReplaceRejectedTokens(HttpStatusCode upstreamError, bool reuseToken)
    {
        using var app = new SubscriptionApiFactory(new FakeMaxioHandler(firstSubscriptionError: upstreamError));
        using var client = await app.SignInShopperAsync(Alice);

        using var response = await client.PostAsJsonAsync(SubscribeUrl, new { planHandle = FakeMaxioHandler.PrimaryPlan });
        await AssertProblemAsync(response, upstreamError);
        Assert.AreEqual(1, app.Maxio.Attempts.Length, "Do not retry an enrollment inline after a provider failure.");
        Assert.AreEqual(0, (await ListMineAsync(client)).Length);

        var subscription = await SubscribeOkAsync(client);
        CollectionAssert.AreEqual(new[] { subscription }, await ListMineAsync(client));
        var attempts = app.Maxio.Attempts;
        Assert.AreEqual(2, attempts.Length);
        Assert.AreEqual(attempts[0].Reference, attempts[1].Reference);
        Assert.AreEqual(reuseToken, attempts[0].Token == attempts[1].Token);
    }

    [TestMethod]
    public async Task ExpiredAmbiguousEnrollmentDoesNotWriteAgain()
    {
        var clock = new TestClock();
        using var app = new SubscriptionApiFactory(new FakeMaxioHandler(firstSubscriptionError: HttpStatusCode.Conflict), clock);
        using var client = await app.SignInShopperAsync(Alice);

        using var first = await client.PostAsJsonAsync(SubscribeUrl, new { planHandle = FakeMaxioHandler.PrimaryPlan });
        await AssertProblemAsync(first, HttpStatusCode.Conflict);
        Assert.AreEqual(1, app.Maxio.Attempts.Length);

        clock.Advance(TimeSpan.FromMinutes(46));
        using var retry = await client.PostAsJsonAsync(SubscribeUrl, new { planHandle = FakeMaxioHandler.PrimaryPlan });
        await AssertProblemAsync(retry, HttpStatusCode.Conflict);
        Assert.AreEqual(1, app.Maxio.Attempts.Length, "Do not reuse or replace a token after the retry window.");
    }

    private static async Task<ShopperSubscription> SubscribeOkAsync(HttpClient client, string planHandle = FakeMaxioHandler.PrimaryPlan)
    {
        using var response = await client.PostAsJsonAsync(SubscribeUrl, new { planHandle });
        return await ReadResponseAsync<ShopperSubscription>(response);
    }

    private static async Task<ShopperSubscription[]> ListMineAsync(HttpClient client)
    {
        using var response = await client.GetAsync(MineUrl);
        return (await ReadResponseAsync<MySubscriptionsResponse>(response)).Subscriptions.ToArray();
    }

    private static async Task<T> ReadResponseAsync<T>(HttpResponseMessage response, HttpStatusCode status = HttpStatusCode.OK) where T : class
    {
        Assert.AreEqual(status, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<T>();
        Assert.IsNotNull(body);
        return body;
    }

    private static async Task AssertProblemAsync(HttpResponseMessage response, HttpStatusCode status)
    {
        Assert.AreEqual(status, response.StatusCode);
        Assert.AreEqual("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        var problem = await response.Content.ReadFromJsonAsync<ProblemDetails>();
        Assert.AreEqual((int)status, problem?.Status);
        Assert.IsFalse((await response.Content.ReadAsStringAsync()).Contains(FakeMaxioHandler.ProviderErrorDetail, StringComparison.Ordinal));
    }

    private sealed class TestClock : TimeProvider
    {
        private DateTimeOffset _now = new(2030, 1, 1, 0, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan elapsed) => _now += elapsed;
    }

    private sealed class SubscriptionApiFactory(FakeMaxioHandler maxio, TimeProvider? clock = null) : WebApplicationFactory<Program>
    {
        private readonly string _databaseSuffix = Guid.NewGuid().ToString("N");
        private readonly string _signingKey = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));

        public FakeMaxioHandler Maxio => maxio;

        // Set the environment before the entry point runs so the host does not load development user secrets.
        protected override IHost CreateHost(IHostBuilder builder) => base.CreateHost(builder.UseEnvironment("Testing"));

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["UseOnlyInMemoryDatabase"] = "true",
                ["Jwt:SigningKey"] = _signingKey,
                ["Maxio:ApiKey"] = "fake-maxio-key",
                ["Maxio:Subdomain"] = "unused-test-subdomain",
                ["Maxio:ProductFamilyHandle"] = FakeMaxioHandler.FamilyHandle,
                ["Maxio:BaseUrl"] = FakeMaxioHandler.BaseUrl
            }));

            builder.ConfigureTestServices(services =>
            {
                services.AddScoped<DbContextOptions<CatalogContext>>(sp => new DbContextOptionsBuilder<CatalogContext>()
                    .UseApplicationServiceProvider(sp).UseInMemoryDatabase("Catalog-" + _databaseSuffix).Options);
                services.AddScoped<DbContextOptions<AppIdentityDbContext>>(sp => new DbContextOptionsBuilder<AppIdentityDbContext>()
                    .UseApplicationServiceProvider(sp).UseInMemoryDatabase("Identity-" + _databaseSuffix).Options);
                if (clock is not null)
                    services.AddSingleton<TimeProvider>(clock);
                services.AddHttpClient("MaxioClient").ConfigurePrimaryHttpMessageHandler(() => maxio);
            });
        }

        public HttpClient CreateApiClient() => CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://localhost"),
            AllowAutoRedirect = false,
            HandleCookies = false
        });

        public async Task<HttpClient> SignInShopperAsync(string email)
        {
            using var scope = Services.CreateScope();
            var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
            var result = await users.CreateAsync(new ApplicationUser { UserName = email, Email = email }, AuthorizationConstants.DEFAULT_PASSWORD);
            Assert.IsTrue(result.Succeeded, string.Join(", ", result.Errors.Select(error => error.Code)));

            var client = CreateApiClient();
            try
            {
                var token = await ApiTokenHelper.GetTokenAsync(client, email);
                client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
                return client;
            }
            catch
            {
                client.Dispose();
                throw;
            }
        }
    }
}
