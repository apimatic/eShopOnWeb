using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Constants;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.PublicApi.AuthEndpoints;
using Microsoft.eShopWeb.PublicApi.Subscriptions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests;

[TestClass]
public class SubscriptionServiceTests
{
    private static DbContextOptions<CatalogContext> NewOptions() =>
        new DbContextOptionsBuilder<CatalogContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;

    private static ApplicationUser User(string id) => new() { Id = id, Email = $"{id}@example.test" };
    private static SubscriptionService Service(CatalogContext db, IMaxioClient fake) => new(db, fake);

    [TestMethod]
    public async Task RejectsUnavailableOrCaseMismatchedPlanWithoutCreatingAnything()
    {
        var fake = new FakeMaxioClient();
        using var db = new CatalogContext(NewOptions());
        var service = Service(db, fake);

        foreach (var handle in new[] { "missing", "BASIC", "" })
        {
            var result = await service.SubscribeAsync(User("alice"), handle, CancellationToken.None);
            Assert.AreEqual(EnrollmentStatus.InvalidPlan, result.Status);
            Assert.IsNull(result.Subscription);
        }

        Assert.AreEqual(0, fake.CustomerCreates);
        Assert.AreEqual(0, fake.SubscriptionCreates);
        Assert.AreEqual(0, await db.SubscriptionIntents.CountAsync());
    }

    [TestMethod]
    public async Task FirstAndRepeatedEnrollmentReusePersistedSubscription()
    {
        var fake = new FakeMaxioClient();
        var options = NewOptions();
        using (var db = new CatalogContext(options))
        {
            var result = await Service(db, fake).SubscribeAsync(User("alice"), "basic", CancellationToken.None);
            Assert.AreEqual(EnrollmentStatus.Completed, result.Status);
            Assert.IsNotNull(result.Subscription);
            Assert.AreEqual("basic", result.Subscription.PlanHandle);
            var intent = await db.SubscriptionIntents.SingleAsync();
            Assert.AreEqual("alice", intent.UserId);
            Assert.AreEqual("basic", intent.ProductHandle);
            Assert.AreEqual(result.Subscription.Id, intent.SubscriptionId);
        }

        using var nextDb = new CatalogContext(options);
        var repeated = await Service(nextDb, fake).SubscribeAsync(User("alice"), "basic", CancellationToken.None);
        Assert.AreEqual(EnrollmentStatus.Completed, repeated.Status);
        Assert.IsNotNull(repeated.Subscription);
        Assert.AreEqual(1, fake.CustomerCreates);
        Assert.AreEqual(1, fake.SubscriptionCreates);
        Assert.AreEqual("eshop-user-alice", fake.Customers.Single().Reference);
        Assert.AreEqual("alice@example.test", fake.Customers.Single().Email);
        Assert.AreEqual((await nextDb.SubscriptionIntents.SingleAsync()).SubscriptionId, repeated.Subscription.Id);
    }

    [TestMethod]
    public async Task ConcurrentClaimsForSameEnrollmentSendOnePost()
    {
        var fake = new FakeMaxioClient { HoldSubscriptionCreate = true };
        var options = NewOptions();
        var barrier = new ClaimBarrier();
        async Task<EnrollmentResult> Enroll()
        {
            using var db = new BarrierCatalogContext(options, barrier);
            return await Service(db, fake).SubscribeAsync(User("alice"), "basic", CancellationToken.None);
        }

        var first = Task.Run(Enroll);
        var second = Task.Run(Enroll);
        try
        {
            await fake.SubscriptionCreateStarted.Task.WaitAsync(TimeSpan.FromSeconds(15));
            var finished = await Task.WhenAny(first, second).WaitAsync(TimeSpan.FromSeconds(15));
            Assert.AreEqual(EnrollmentStatus.Pending, (await finished).Status);
            Assert.AreEqual(1, fake.SubscriptionCreates);
        }
        finally
        {
            fake.ReleaseSubscriptionCreate.TrySetResult(true);
        }

        var results = await Task.WhenAll(first, second).WaitAsync(TimeSpan.FromSeconds(15));
        Assert.AreEqual(1, results.Count(x => x.Status == EnrollmentStatus.Completed));
        Assert.AreEqual(1, results.Count(x => x.Status == EnrollmentStatus.Pending));
        using var check = new CatalogContext(options);
        Assert.AreEqual(1, await check.SubscriptionIntents.CountAsync());
    }

    [TestMethod]
    public async Task DifferentUsersHaveSeparateSubscriptionsAndLists()
    {
        var fake = new FakeMaxioClient();
        var options = NewOptions();
        using var db = new CatalogContext(options);
        var service = Service(db, fake);
        var alice = User("alice");
        var bob = User("bob");
        var aliceResult = await service.SubscribeAsync(alice, "basic", CancellationToken.None);
        var bobResult = await service.SubscribeAsync(bob, "basic", CancellationToken.None);

        Assert.AreEqual(EnrollmentStatus.Completed, aliceResult.Status);
        Assert.AreEqual(EnrollmentStatus.Completed, bobResult.Status);
        Assert.AreNotEqual(aliceResult.Subscription!.Id, bobResult.Subscription!.Id);
        Assert.AreNotEqual(aliceResult.Subscription.CustomerId, bobResult.Subscription.CustomerId);
        Assert.AreEqual(2, fake.SubscriptionCreates);
        Assert.AreEqual(2, await db.SubscriptionIntents.CountAsync());
        var aliceMine = await service.GetMineAsync(alice, CancellationToken.None);
        var bobMine = await service.GetMineAsync(bob, CancellationToken.None);
        Assert.AreEqual(aliceResult.Subscription.Id, aliceMine.Single().Id);
        Assert.AreEqual(bobResult.Subscription.Id, bobMine.Single().Id);
        Assert.AreEqual(0, (await service.GetMineAsync(User("unknown"), CancellationToken.None)).Count);
    }

    [TestMethod]
    public async Task RenamedHandleWithSameProductIdReturnsConflictWithoutCreatingAgain()
    {
        var fake = new FakeMaxioClient();
        var options = NewOptions();
        using var firstDb = new CatalogContext(options);
        var first = await Service(firstDb, fake).SubscribeAsync(User("alice"), "basic", CancellationToken.None);
        Assert.AreEqual(EnrollmentStatus.Completed, first.Status);
        fake.Plans = new[] { new SubscriptionPlan { Id = 1, Handle = "renamed" } };
        using var secondDb = new CatalogContext(options);
        var renamed = await Service(secondDb, fake).SubscribeAsync(User("alice"), "renamed", CancellationToken.None);
        Assert.AreEqual(EnrollmentStatus.Conflict, renamed.Status);
        Assert.IsNull(renamed.Subscription);
        Assert.AreEqual(1, fake.SubscriptionCreates);
        Assert.AreEqual(1, await secondDb.SubscriptionIntents.CountAsync());
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task ProductIdReassignedToDifferentHandleReturnsConflictWithoutCreatingAgain(bool pending)
    {
        var fake = new FakeMaxioClient { FailSubscriptionCreate = pending ? new HttpRequestException("uncertain") : null };
        var options = NewOptions();
        using var firstDb = new CatalogContext(options);
        if (pending)
            await Assert.ThrowsExceptionAsync<HttpRequestException>(async () => await Service(firstDb, fake).SubscribeAsync(User("alice"), "basic", CancellationToken.None));
        else
            Assert.AreEqual(EnrollmentStatus.Completed, (await Service(firstDb, fake).SubscribeAsync(User("alice"), "basic", CancellationToken.None)).Status);

        // A re-seed can assign the previous ID to an unrelated new product.
        fake.Plans = new[] { new SubscriptionPlan { Id = 1, Handle = "premium", Name = "Premium" } };
        using var secondDb = new CatalogContext(options);
        var reassigned = await Service(secondDb, fake).SubscribeAsync(User("alice"), "premium", CancellationToken.None);
        Assert.AreEqual(EnrollmentStatus.Conflict, reassigned.Status);
        Assert.IsNull(reassigned.Subscription);
        Assert.AreEqual(1, fake.SubscriptionCreates);
        var intent = await secondDb.SubscriptionIntents.SingleAsync();
        Assert.AreEqual("basic", intent.ProductHandle);
    }

    [TestMethod]
    public async Task ReseededProductWithSameHandleReusesClaim()
    {
        var fake = new FakeMaxioClient();
        var options = NewOptions();
        using var firstDb = new CatalogContext(options);
        var first = await Service(firstDb, fake).SubscribeAsync(User("alice"), "basic", CancellationToken.None);
        fake.Plans = new[] { new SubscriptionPlan { Id = 42, Handle = "basic" } };
        using var secondDb = new CatalogContext(options);
        var reseeded = await Service(secondDb, fake).SubscribeAsync(User("alice"), "basic", CancellationToken.None);
        Assert.AreEqual(EnrollmentStatus.Completed, reseeded.Status);
        Assert.AreEqual(first.Subscription!.Id, reseeded.Subscription!.Id);
        Assert.AreEqual(1, fake.SubscriptionCreates);
        Assert.AreEqual(1, await secondDb.SubscriptionIntents.CountAsync());
    }

    [TestMethod]
    public async Task SeparateSiteAliasesReturningSameSiteIdReuseClaim()
    {
        var fake = new FakeMaxioClient { Site = new MaxioSite { Id = 123 } };
        var options = NewOptions();
        var direct = new AliasMaxioClient("https://direct.example.test/", fake);
        var proxy = new AliasMaxioClient("https://proxy.example.test/", fake);
        Assert.AreNotEqual(direct.Address, proxy.Address);
        using var firstDb = new CatalogContext(options);
        var first = await Service(firstDb, direct).SubscribeAsync(User("alice"), "basic", CancellationToken.None);
        using var secondDb = new CatalogContext(options);
        var second = await Service(secondDb, proxy).SubscribeAsync(User("alice"), "basic", CancellationToken.None);
        Assert.AreEqual(EnrollmentStatus.Completed, second.Status);
        Assert.AreEqual(first.Subscription!.Id, second.Subscription!.Id);
        Assert.AreEqual(1, fake.SubscriptionCreates);
        Assert.AreEqual(1, await secondDb.SubscriptionIntents.CountAsync());
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task UnavailablePlanPreservesExistingCompletedOrPendingClaim(bool pending)
    {
        var fake = new FakeMaxioClient { FailSubscriptionCreate = pending ? new HttpRequestException("uncertain") : null };
        var options = NewOptions();
        using var firstDb = new CatalogContext(options);
        EnrollmentResult? first = null;
        if (pending)
            await Assert.ThrowsExceptionAsync<HttpRequestException>(async () => await Service(firstDb, fake).SubscribeAsync(User("alice"), "basic", CancellationToken.None));
        else
            first = await Service(firstDb, fake).SubscribeAsync(User("alice"), "basic", CancellationToken.None);
        fake.Plans = Array.Empty<SubscriptionPlan>();
        using var secondDb = new CatalogContext(options);
        var repeated = await Service(secondDb, fake).SubscribeAsync(User("alice"), "basic", CancellationToken.None);
        Assert.AreEqual(pending ? EnrollmentStatus.Pending : EnrollmentStatus.Completed, repeated.Status);
        if (pending) Assert.IsNull(repeated.Subscription);
        else Assert.AreEqual(first!.Subscription!.Id, repeated.Subscription!.Id);
        Assert.AreEqual(1, fake.SubscriptionCreates);
        Assert.AreEqual(1, await secondDb.SubscriptionIntents.CountAsync());
    }

    [TestMethod]
    public async Task SitePreflightFailureDoesNotLeaveClaimAndCanRetry()
    {
        var fake = new FakeMaxioClient { SiteLookupFailures = 1 };
        var options = NewOptions();
        using var firstDb = new CatalogContext(options);
        await Assert.ThrowsExceptionAsync<HttpRequestException>(async () => await Service(firstDb, fake).SubscribeAsync(User("alice"), "basic", CancellationToken.None));
        Assert.AreEqual(0, await firstDb.SubscriptionIntents.CountAsync());
        Assert.AreEqual(0, fake.SubscriptionCreates);
        using var secondDb = new CatalogContext(options);
        var retry = await Service(secondDb, fake).SubscribeAsync(User("alice"), "basic", CancellationToken.None);
        Assert.AreEqual(EnrollmentStatus.Completed, retry.Status);
        Assert.AreEqual(1, fake.SubscriptionCreates);
    }

    [TestMethod]
    public async Task FailureBeforeSubscriptionPostAllowsSafeRetry()
    {
        var fake = new FakeMaxioClient { CustomerLookupFailures = 1 };
        var options = NewOptions();
        using (var db = new CatalogContext(options))
        {
            await Assert.ThrowsExceptionAsync<HttpRequestException>(async () =>
                await Service(db, fake).SubscribeAsync(User("alice"), "basic", CancellationToken.None));
            Assert.AreEqual(0, await db.SubscriptionIntents.CountAsync());
            Assert.AreEqual(0, fake.SubscriptionCreates);
        }

        using var retryDb = new CatalogContext(options);
        var result = await Service(retryDb, fake).SubscribeAsync(User("alice"), "basic", CancellationToken.None);
        Assert.AreEqual(EnrollmentStatus.Completed, result.Status);
        Assert.AreEqual(1, fake.SubscriptionCreates);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task UncertainPostOutcomeIsNeverRetried(bool cancelled)
    {
        var fake = new FakeMaxioClient
        {
            FailSubscriptionCreate = cancelled ? new OperationCanceledException("uncertain") : new HttpRequestException("uncertain"),
            CreateBeforeFailure = true
        };
        var options = NewOptions();
        using (var db = new CatalogContext(options))
        {
            var task = Service(db, fake).SubscribeAsync(User("alice"), "basic", CancellationToken.None);
            if (cancelled) await Assert.ThrowsExceptionAsync<OperationCanceledException>(async () => await task);
            else await Assert.ThrowsExceptionAsync<HttpRequestException>(async () => await task);
        }

        using var nextDb = new CatalogContext(options);
        var result = await Service(nextDb, fake).SubscribeAsync(User("alice"), "basic", CancellationToken.None);
        Assert.AreEqual(EnrollmentStatus.Pending, result.Status);
        Assert.IsNull(result.Subscription);
        Assert.AreEqual(1, fake.SubscriptionCreates);
        Assert.IsNull((await nextDb.SubscriptionIntents.SingleAsync()).SubscriptionId);
        Assert.AreEqual(1, (await Service(nextDb, fake).GetMineAsync(User("alice"), CancellationToken.None)).Count);
    }

    // Two endpoint configurations can point at the same backing site. The service
    // sees only the returned site identity, not the URL used by each client.
    private sealed class AliasMaxioClient : IMaxioClient
    {
        private readonly FakeMaxioClient _site;
        public Uri Address { get; }
        public AliasMaxioClient(string address, FakeMaxioClient site) { Address = new Uri(address); _site = site; }
        public Task<MaxioSite> GetSiteAsync(CancellationToken ct) => _site.GetSiteAsync(ct);
        public Task<IReadOnlyList<SubscriptionPlan>> GetPlansAsync(CancellationToken ct) => _site.GetPlansAsync(ct);
        public Task<MaxioCustomer?> FindCustomerByReferenceAsync(string reference, CancellationToken ct) => _site.FindCustomerByReferenceAsync(reference, ct);
        public Task<MaxioCustomer> CreateCustomerAsync(string reference, string email, string firstName, string lastName, CancellationToken ct) => _site.CreateCustomerAsync(reference, email, firstName, lastName, ct);
        public Task<MaxioSubscription> CreateSubscriptionAsync(long customerId, string productHandle, string reference, MaxioSite site, CancellationToken ct) => _site.CreateSubscriptionAsync(customerId, productHandle, reference, site, ct);
        public Task<MaxioSubscription> GetSubscriptionAsync(long id, CancellationToken ct) => _site.GetSubscriptionAsync(id, ct);
        public Task<IReadOnlyList<MaxioSubscription>> GetCustomerSubscriptionsAsync(long customerId, CancellationToken ct) => _site.GetCustomerSubscriptionsAsync(customerId, ct);
    }

    private sealed class ClaimBarrier
    {
        private int _arrivals;
        private readonly TaskCompletionSource<bool> _both = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task WaitAsync()
        {
            if (Interlocked.Increment(ref _arrivals) == 2) _both.TrySetResult(true);
            return _both.Task.WaitAsync(TimeSpan.FromSeconds(15));
        }
    }

    private sealed class BarrierCatalogContext : CatalogContext
    {
        private readonly ClaimBarrier _barrier;
        public BarrierCatalogContext(DbContextOptions<CatalogContext> options, ClaimBarrier barrier) : base(options) => _barrier = barrier;
        public override async Task<int> SaveChangesAsync(CancellationToken cancellationToken = default)
        {
            if (ChangeTracker.Entries<SubscriptionIntent>().Any(x => x.State == EntityState.Added)) await _barrier.WaitAsync();
            return await base.SaveChangesAsync(cancellationToken);
        }
    }
}

[TestClass]
public class SubscriptionHttpTests
{
    private static WebApplicationFactory<Program> CreateFactory(FakeMaxioClient fake) =>
        new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Development");
            builder.ConfigureAppConfiguration((_, configuration) => configuration.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["UseOnlyInMemoryDatabase"] = "true",
                ["Maxio:BaseUrl"] = "https://billing.example.test/"
            }));
            var databaseId = Guid.NewGuid().ToString();
            builder.ConfigureTestServices(services =>
            {
                services.RemoveAll<DbContextOptions<CatalogContext>>();
                services.RemoveAll<DbContextOptions<AppIdentityDbContext>>();
                services.AddDbContext<CatalogContext>(options => options.UseInMemoryDatabase("catalog-" + databaseId));
                services.AddDbContext<AppIdentityDbContext>(options => options.UseInMemoryDatabase("identity-" + databaseId));
                services.RemoveAll<IMaxioClient>();
                services.AddSingleton<IMaxioClient>(fake);
            });
        });

    private static async Task AuthenticateAsync(HttpClient client, string username)
    {
        using var response = await client.PostAsJsonAsync("api/authenticate", new AuthenticateRequest
        {
            Username = username,
            Password = AuthorizationConstants.DEFAULT_PASSWORD
        });
        response.EnsureSuccessStatusCode();
        var result = await response.Content.ReadFromJsonAsync<AuthenticateResponse>();
        Assert.IsNotNull(result);
        Assert.IsTrue(result.Result);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", result.Token);
    }

    [TestMethod]
    public async Task RoutesRequireJwtAndAuthenticatedUsersSeeOnlyTheirOwnSubscriptions()
    {
        var fake = new FakeMaxioClient();
        using var factory = CreateFactory(fake);
        using var alice = factory.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });
        using var bob = factory.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });

        using (var plans = await alice.GetAsync("api/subscription-plans")) Assert.AreEqual(HttpStatusCode.Unauthorized, plans.StatusCode);
        using (var post = await alice.PostAsJsonAsync("api/subscriptions", new { productHandle = "basic" })) Assert.AreEqual(HttpStatusCode.Unauthorized, post.StatusCode);
        using (var mine = await alice.GetAsync("api/my-subscriptions")) Assert.AreEqual(HttpStatusCode.Unauthorized, mine.StatusCode);
        Assert.AreEqual(0, fake.SubscriptionCreates);

        await AuthenticateAsync(alice, "demouser@microsoft.com");
        await AuthenticateAsync(bob, "admin@microsoft.com");
        using (var plans = await alice.GetAsync("api/subscription-plans"))
        {
            Assert.AreEqual(HttpStatusCode.OK, plans.StatusCode);
            Assert.AreEqual("no-store", plans.Headers.CacheControl?.ToString());
            Assert.AreEqual("basic", (await plans.Content.ReadFromJsonAsync<SubscriptionPlan[]>())!.Single().Handle);
        }
        using (var invalid = await alice.PostAsJsonAsync("api/subscriptions", new { productHandle = "not-a-plan" })) Assert.AreEqual(HttpStatusCode.BadRequest, invalid.StatusCode);
        using (var blank = await alice.PostAsJsonAsync("api/subscriptions", new { productHandle = " " })) Assert.AreEqual(HttpStatusCode.BadRequest, blank.StatusCode);
        using var created = await alice.PostAsJsonAsync("api/subscriptions", new { productHandle = "basic", userId = "someone-else" });
        Assert.AreEqual(HttpStatusCode.OK, created.StatusCode);
        var subscription = await created.Content.ReadFromJsonAsync<MaxioSubscription>();
        Assert.IsNotNull(subscription);
        using var repeated = await alice.PostAsJsonAsync("api/subscriptions", new { productHandle = "basic" });
        Assert.AreEqual(HttpStatusCode.OK, repeated.StatusCode);
        Assert.AreEqual(subscription.Id, (await repeated.Content.ReadFromJsonAsync<MaxioSubscription>())!.Id);
        fake.Plans = new[] { new SubscriptionPlan { Id = 1, Handle = "premium" } };
        using var conflict = await alice.PostAsJsonAsync("api/subscriptions", new { productHandle = "premium" });
        Assert.AreEqual(HttpStatusCode.Conflict, conflict.StatusCode);
        Assert.AreEqual("no-store", conflict.Headers.CacheControl?.ToString());
        using var aliceMine = await alice.GetAsync("api/my-subscriptions");
        using var bobMine = await bob.GetAsync("api/my-subscriptions");
        Assert.AreEqual(HttpStatusCode.OK, aliceMine.StatusCode);
        Assert.AreEqual(subscription.Id, (await aliceMine.Content.ReadFromJsonAsync<MaxioSubscription[]>())!.Single().Id);
        Assert.AreEqual(HttpStatusCode.OK, bobMine.StatusCode);
        Assert.AreEqual(0, (await bobMine.Content.ReadFromJsonAsync<MaxioSubscription[]>())!.Length);
        Assert.AreEqual(1, fake.SubscriptionCreates);
    }

    [TestMethod]
    public async Task UnknownPostOutcomeReturnsSanitizedErrorThenPendingWithoutRetry()
    {
        var fake = new FakeMaxioClient { FailSubscriptionCreate = new HttpRequestException("sensitive-upstream-details") };
        using var factory = CreateFactory(fake);
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });
        await AuthenticateAsync(client, "demouser@microsoft.com");
        using var failed = await client.PostAsJsonAsync("api/subscriptions", new { productHandle = "basic" });
        Assert.AreEqual(HttpStatusCode.BadGateway, failed.StatusCode);
        Assert.AreEqual("no-store", failed.Headers.CacheControl?.ToString());
        Assert.IsFalse((await failed.Content.ReadAsStringAsync()).Contains("sensitive-upstream-details", StringComparison.Ordinal));
        using var retry = await client.PostAsJsonAsync("api/subscriptions", new { productHandle = "basic" });
        Assert.AreEqual(HttpStatusCode.Accepted, retry.StatusCode);
        StringAssert.Contains(await retry.Content.ReadAsStringAsync(), "pending");
        Assert.AreEqual(1, fake.SubscriptionCreates);
    }
}

internal sealed class FakeMaxioClient : IMaxioClient
{
    private readonly ConcurrentDictionary<string, MaxioCustomer> _customers = new();
    private readonly ConcurrentDictionary<long, MaxioSubscription> _subscriptions = new();
    private int _customerCreates;
    private int _subscriptionCreates;
    private int _customerLookupFailures;
    private int _siteLookupFailures;
    private long _nextCustomerId;
    private long _nextSubscriptionId;
    public int CustomerCreates => Volatile.Read(ref _customerCreates);
    public int SubscriptionCreates => Volatile.Read(ref _subscriptionCreates);
    public IEnumerable<MaxioCustomer> Customers => _customers.Values;
    public bool HoldSubscriptionCreate { get; init; }
    public bool CreateBeforeFailure { get; init; }
    public int CustomerLookupFailures { init => _customerLookupFailures = value; }
    public int SiteLookupFailures { init => _siteLookupFailures = value; }
    public MaxioSite Site { get; set; } = new() { Id = 1 };
    public IReadOnlyList<SubscriptionPlan> Plans { get; set; } = new[] { new SubscriptionPlan { Id = 1, Handle = "basic", Name = "Basic" } };
    public Exception? FailSubscriptionCreate { get; init; }
    public TaskCompletionSource<bool> SubscriptionCreateStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public TaskCompletionSource<bool> ReleaseSubscriptionCreate { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public Task<MaxioSite> GetSiteAsync(CancellationToken cancellationToken)
    {
        if (Interlocked.Decrement(ref _siteLookupFailures) >= 0) throw new HttpRequestException("site lookup failed");
        return Task.FromResult(Site);
    }
    public Task<IReadOnlyList<SubscriptionPlan>> GetPlansAsync(CancellationToken cancellationToken) => Task.FromResult(Plans);
    public Task<MaxioCustomer?> FindCustomerByReferenceAsync(string reference, CancellationToken cancellationToken)
    {
        if (Interlocked.Decrement(ref _customerLookupFailures) >= 0) throw new HttpRequestException("customer lookup failed");
        return Task.FromResult(_customers.TryGetValue(reference, out var customer) ? customer : null);
    }
    public Task<MaxioCustomer> CreateCustomerAsync(string reference, string email, string firstName, string lastName, CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref _customerCreates);
        var customer = new MaxioCustomer { Id = Interlocked.Increment(ref _nextCustomerId), Reference = reference, Email = email, FirstName = firstName, LastName = lastName };
        return Task.FromResult(_customers.GetOrAdd(reference, customer));
    }
    public async Task<MaxioSubscription> CreateSubscriptionAsync(long customerId, string productHandle, string reference, MaxioSite site, CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref _subscriptionCreates);
        SubscriptionCreateStarted.TrySetResult(true);
        if (HoldSubscriptionCreate) await ReleaseSubscriptionCreate.Task.WaitAsync(TimeSpan.FromSeconds(15));
        var subscription = new MaxioSubscription { Id = Interlocked.Increment(ref _nextSubscriptionId), CustomerId = customerId, PlanHandle = productHandle, Reference = reference, State = "active" };
        if (FailSubscriptionCreate is null || CreateBeforeFailure) _subscriptions[subscription.Id] = subscription;
        if (FailSubscriptionCreate is not null) throw FailSubscriptionCreate;
        return subscription;
    }
    public Task<MaxioSubscription> GetSubscriptionAsync(long id, CancellationToken cancellationToken) => Task.FromResult(_subscriptions[id]);
    public Task<IReadOnlyList<MaxioSubscription>> GetCustomerSubscriptionsAsync(long customerId, CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyList<MaxioSubscription>>(_subscriptions.Values.Where(x => x.CustomerId == customerId).ToArray());
}
