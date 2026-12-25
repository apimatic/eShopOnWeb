using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Constants;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.PublicApi.Maxio;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests;

[TestClass]
[DoNotParallelize]
public class SubscriptionEndpointTests
{
    private const string DemoUser = "demouser@microsoft.com";
    private const string AdminUser = "admin@microsoft.com";

    [ClassCleanup]
    public static void Cleanup() => SubscriptionFixture.DisposeFactory();

    [TestMethod]
    public async Task Subscription_endpoints_require_bearer_authentication()
    {
        using var fixture = new SubscriptionFixture();
        using var client = fixture.CreateClient();
        using var plans = await client.GetAsync("/api/subscription-plans");
        using var mine = await client.GetAsync("/api/my-subscriptions");
        using var create = await client.PostAsJsonAsync("/api/subscriptions", new { productHandle = "basic" });

        Assert.AreEqual(HttpStatusCode.Unauthorized, plans.StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, mine.StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, create.StatusCode);
        Assert.AreEqual(0, fixture.Maxio.ProductCalls);
        Assert.AreEqual(0, fixture.Maxio.CustomerLookups);
        Assert.AreEqual(0, fixture.Maxio.SubscriptionPosts);
    }

    [TestMethod]
    public async Task Plans_are_returned_from_the_configured_family()
    {
        using var fixture = new SubscriptionFixture();
        using var client = await fixture.AuthenticatedClientAsync(DemoUser);
        using var response = await client.GetAsync("/api/subscription-plans");
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        using var json = await ReadJsonAsync(response);
        var plans = json.RootElement.GetProperty("plans").EnumerateArray().ToArray();
        Assert.AreEqual(1, plans.Length);
        Assert.AreEqual("basic", plans[0].GetProperty("handle").GetString());
        Assert.AreEqual("Basic", plans[0].GetProperty("name").GetString());
        Assert.AreEqual(1200L, plans[0].GetProperty("priceInCents").GetInt64());
        Assert.AreEqual(1, plans[0].GetProperty("interval").GetInt32());
        Assert.AreEqual("month", plans[0].GetProperty("intervalUnit").GetString());
        Assert.IsTrue(plans[0].GetProperty("requiresPaymentMethod").GetBoolean());
        Assert.AreEqual(1, fixture.Maxio.ProductCalls);
    }

    [TestMethod]
    public async Task Create_then_list_returns_the_created_subscription()
    {
        using var fixture = new SubscriptionFixture();
        using var client = await fixture.AuthenticatedClientAsync(DemoUser);
        using var before = await client.GetAsync("/api/my-subscriptions");
        Assert.AreEqual(HttpStatusCode.OK, before.StatusCode);
        using (var json = await ReadJsonAsync(before))
            Assert.AreEqual(0, json.RootElement.GetProperty("subscriptions").GetArrayLength());

        using var created = await client.PostAsJsonAsync("/api/subscriptions", new { productHandle = "basic" });
        Assert.AreEqual(HttpStatusCode.OK, created.StatusCode);
        using var createdJson = await ReadJsonAsync(created);
        long id = createdJson.RootElement.GetProperty("id").GetInt64();
        Assert.AreEqual("basic", createdJson.RootElement.GetProperty("planHandle").GetString());
        Assert.AreEqual("active", createdJson.RootElement.GetProperty("state").GetString());

        using var listed = await client.GetAsync("/api/my-subscriptions");
        Assert.AreEqual(HttpStatusCode.OK, listed.StatusCode);
        using var listedJson = await ReadJsonAsync(listed);
        var subscriptions = listedJson.RootElement.GetProperty("subscriptions");
        Assert.AreEqual(1, subscriptions.GetArrayLength());
        Assert.AreEqual(id, subscriptions[0].GetProperty("id").GetInt64());
        Assert.AreEqual("basic", subscriptions[0].GetProperty("planHandle").GetString());
        Assert.AreEqual(1, fixture.Maxio.SubscriptionPosts);
    }

    [TestMethod]
    public async Task Concurrent_duplicates_make_one_remote_subscription_post()
    {
        using var fixture = new SubscriptionFixture();
        fixture.Maxio.BlockSubscriptionPost = true;
        using var client = await fixture.AuthenticatedClientAsync(DemoUser);
        var first = client.PostAsJsonAsync("/api/subscriptions", new { productHandle = "basic" });
        HttpResponseMessage? firstResponse = null;
        try
        {
            await fixture.Maxio.PostStarted.Task.WaitAsync(TimeSpan.FromSeconds(15));
            var duplicates = await Task.WhenAll(Enumerable.Range(0, 8)
                .Select(_ => client.PostAsJsonAsync("/api/subscriptions", new { productHandle = "basic" })));
            try
            {
                Guid? operationId = null;
                foreach (var duplicate in duplicates)
                {
                    Assert.AreEqual(HttpStatusCode.Accepted, duplicate.StatusCode);
                    using var json = await ReadJsonAsync(duplicate);
                    Assert.AreEqual("pending_review", json.RootElement.GetProperty("status").GetString());
                    var id = json.RootElement.GetProperty("operationId").GetGuid();
                    operationId ??= id;
                    Assert.AreEqual(operationId.Value, id);
                }
                Assert.AreEqual(1, fixture.Maxio.SubscriptionPosts);
            }
            finally
            {
                foreach (var duplicate in duplicates) duplicate.Dispose();
            }
        }
        finally
        {
            fixture.Maxio.ReleasePost.TrySetResult(true);
            firstResponse = await first;
        }
        using (firstResponse)
        {
            Assert.AreEqual(HttpStatusCode.OK, firstResponse.StatusCode);
            using var firstJson = await ReadJsonAsync(firstResponse);
            using var replay = await client.PostAsJsonAsync("/api/subscriptions", new { productHandle = "basic" });
            Assert.AreEqual(HttpStatusCode.OK, replay.StatusCode);
            using var replayJson = await ReadJsonAsync(replay);
            Assert.AreEqual(firstJson.RootElement.GetProperty("id").GetInt64(), replayJson.RootElement.GetProperty("id").GetInt64());
            Assert.AreEqual(1, fixture.Maxio.SubscriptionPosts);
        }
    }

    [TestMethod]
    public async Task Unknown_remote_outcome_is_persisted_and_never_replayed()
    {
        using var fixture = new SubscriptionFixture();
        fixture.Maxio.LoseSubscriptionResponse = true;
        using var client = await fixture.AuthenticatedClientAsync(DemoUser);
        using var first = await client.PostAsJsonAsync("/api/subscriptions", new { productHandle = "basic" });
        Assert.AreEqual(HttpStatusCode.Accepted, first.StatusCode);
        using var firstJson = await ReadJsonAsync(first);
        var operationId = firstJson.RootElement.GetProperty("operationId").GetGuid();
        Assert.AreEqual("pending_review", firstJson.RootElement.GetProperty("status").GetString());

        using var retry = await client.PostAsJsonAsync("/api/subscriptions", new { productHandle = "basic" });
        Assert.AreEqual(HttpStatusCode.Accepted, retry.StatusCode);
        using var retryJson = await ReadJsonAsync(retry);
        Assert.AreEqual(operationId, retryJson.RootElement.GetProperty("operationId").GetGuid());
        Assert.AreEqual("pending_review", retryJson.RootElement.GetProperty("status").GetString());
        Assert.AreEqual(1, fixture.Maxio.SubscriptionPosts);
        Assert.AreEqual(1, fixture.Maxio.StoredSubscriptionCount);
        using var scope = fixture.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<CatalogContext>();
        var operation = await db.SubscriptionOperations.AsNoTracking().SingleAsync();
        Assert.AreEqual(operationId, operation.Id);
        Assert.AreEqual(SubscriptionOperationStatus.OutcomeUnknown, operation.Status);
    }

    [TestMethod]
    public async Task Subscriptions_and_idempotency_are_isolated_between_accounts()
    {
        using var fixture = new SubscriptionFixture();
        using var alice = await fixture.AuthenticatedClientAsync(DemoUser);
        using var bob = await fixture.AuthenticatedClientAsync(AdminUser);
        using var aliceCreate = await alice.PostAsJsonAsync("/api/subscriptions", new { productHandle = "basic" });
        Assert.AreEqual(HttpStatusCode.OK, aliceCreate.StatusCode);
        using var aliceJson = await ReadJsonAsync(aliceCreate);
        long aliceId = aliceJson.RootElement.GetProperty("id").GetInt64();

        using var bobBefore = await bob.GetAsync("/api/my-subscriptions");
        Assert.AreEqual(HttpStatusCode.OK, bobBefore.StatusCode);
        using (var json = await ReadJsonAsync(bobBefore))
            Assert.AreEqual(0, json.RootElement.GetProperty("subscriptions").GetArrayLength());
        using var bobCreate = await bob.PostAsJsonAsync("/api/subscriptions", new { productHandle = "basic" });
        Assert.AreEqual(HttpStatusCode.OK, bobCreate.StatusCode);
        using var bobJson = await ReadJsonAsync(bobCreate);
        long bobId = bobJson.RootElement.GetProperty("id").GetInt64();
        Assert.AreNotEqual(aliceId, bobId);
        Assert.AreEqual(2, fixture.Maxio.SubscriptionPosts);

        using var aliceList = await alice.GetAsync("/api/my-subscriptions");
        using var bobList = await bob.GetAsync("/api/my-subscriptions");
        Assert.AreEqual(HttpStatusCode.OK, aliceList.StatusCode);
        Assert.AreEqual(HttpStatusCode.OK, bobList.StatusCode);
        using var aliceListJson = await ReadJsonAsync(aliceList);
        using var bobListJson = await ReadJsonAsync(bobList);
        var aliceSubscriptions = aliceListJson.RootElement.GetProperty("subscriptions");
        var bobSubscriptions = bobListJson.RootElement.GetProperty("subscriptions");
        Assert.AreEqual(1, aliceSubscriptions.GetArrayLength());
        Assert.AreEqual(1, bobSubscriptions.GetArrayLength());
        Assert.AreEqual(aliceId, aliceSubscriptions[0].GetProperty("id").GetInt64());
        Assert.AreEqual(bobId, bobSubscriptions[0].GetProperty("id").GetInt64());
    }

    [TestMethod]
    public async Task Product_outside_family_is_rejected_before_any_customer_or_subscription_creation()
    {
        using var fixture = new SubscriptionFixture();
        using var client = await fixture.AuthenticatedClientAsync(DemoUser);
        using var response = await client.PostAsJsonAsync("/api/subscriptions", new { productHandle = "other-family-plan" });
        Assert.AreEqual(HttpStatusCode.NotFound, response.StatusCode);
        Assert.AreEqual(1, fixture.Maxio.ProductCalls);
        Assert.AreEqual(0, fixture.Maxio.CustomerLookups);
        Assert.AreEqual(0, fixture.Maxio.CustomerPosts);
        Assert.AreEqual(0, fixture.Maxio.SubscriptionPosts);
        using var scope = fixture.Services.CreateScope();
        Assert.AreEqual(0, await scope.ServiceProvider.GetRequiredService<CatalogContext>().SubscriptionOperations.CountAsync());
    }

    private static async Task<JsonDocument> ReadJsonAsync(HttpResponseMessage response) =>
        JsonDocument.Parse(await response.Content.ReadAsStringAsync());

    private sealed class SubscriptionFixture : IDisposable
    {
        // Starting another host after SqlClient is loaded can break AddEndpoints assembly
        // scanning, so this class shares one host and clears its test data between tests.
        private static readonly FakeMaxioClient SharedMaxio = new();
        private static readonly Lazy<WebApplicationFactory<Program>> Factory = new(CreateFactory);
        private WebApplicationFactory<Program> _factory => Factory.Value;
        public FakeMaxioClient Maxio => SharedMaxio;
        public IServiceProvider Services => _factory.Services;

        public SubscriptionFixture()
        {
            using var scope = Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<CatalogContext>();
            db.SubscriptionOperations.RemoveRange(db.SubscriptionOperations);
            db.SaveChanges();
            SharedMaxio.Reset();
        }

        private static WebApplicationFactory<Program> CreateFactory()
        {
            var catalogName = "subscription-catalog-" + Guid.NewGuid();
            var identityName = "subscription-identity-" + Guid.NewGuid();
            return new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            {
                builder.UseEnvironment("Testing");
                builder.ConfigureServices(services =>
                {
                    services.RemoveAll<DbContextOptions<CatalogContext>>();
                    services.RemoveAll<DbContextOptions<AppIdentityDbContext>>();
                    services.AddDbContext<CatalogContext>(options => options.UseInMemoryDatabase(catalogName));
                    services.AddDbContext<AppIdentityDbContext>(options => options.UseInMemoryDatabase(identityName));
                    services.RemoveAll<IMaxioClient>();
                    services.AddSingleton<IMaxioClient>(SharedMaxio);
                });
            });
        }

        public HttpClient CreateClient() => _factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://localhost"),
            AllowAutoRedirect = false,
            HandleCookies = false
        });

        public async Task<HttpClient> AuthenticatedClientAsync(string userName)
        {
            var client = CreateClient();
            using var login = await client.PostAsJsonAsync("/api/authenticate", new { username = userName, password = AuthorizationConstants.DEFAULT_PASSWORD });
            Assert.AreEqual(HttpStatusCode.OK, login.StatusCode);
            using var json = await ReadJsonAsync(login);
            Assert.IsTrue(json.RootElement.GetProperty("result").GetBoolean(), "Seeded user could not log in.");
            var token = json.RootElement.GetProperty("token").GetString();
            Assert.IsFalse(string.IsNullOrWhiteSpace(token));
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
            return client;
        }

        public void Dispose() { }

        public static void DisposeFactory()
        {
            if (Factory.IsValueCreated) Factory.Value.Dispose();
        }
    }

    private sealed class FakeMaxioClient : IMaxioClient
    {
        private readonly object _gate = new();
        private readonly Dictionary<string, MaxioCustomer> _customers = new(StringComparer.Ordinal);
        private readonly Dictionary<long, MaxioSubscription> _subscriptions = new();
        private long _nextCustomerId;
        private long _nextSubscriptionId;
        private int _productCalls;
        private int _customerLookups;
        private int _customerPosts;
        private int _subscriptionPosts;
        private readonly MaxioProduct _product = new()
        {
            Id = 1, Handle = "basic", Name = "Basic", Description = "Monthly plan", PriceInCents = 1200,
            Interval = 1, IntervalUnit = "month", RequireCreditCard = true
        };

        public Uri BaseUri { get; } = new("https://billing.example.test/");
        public int ProductCalls => Volatile.Read(ref _productCalls);
        public int CustomerLookups => Volatile.Read(ref _customerLookups);
        public int CustomerPosts => Volatile.Read(ref _customerPosts);
        public int SubscriptionPosts => Volatile.Read(ref _subscriptionPosts);
        public int StoredSubscriptionCount { get { lock (_gate) return _subscriptions.Count; } }
        public bool BlockSubscriptionPost { get; set; }
        public bool LoseSubscriptionResponse { get; set; }
        public TaskCompletionSource<bool> PostStarted { get; private set; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<bool> ReleasePost { get; private set; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void Reset()
        {
            lock (_gate)
            {
                _customers.Clear();
                _subscriptions.Clear();
                _nextCustomerId = _nextSubscriptionId = 0;
                _productCalls = _customerLookups = _customerPosts = _subscriptionPosts = 0;
                BlockSubscriptionPost = LoseSubscriptionResponse = false;
                PostStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
                ReleasePost = new(TaskCreationOptions.RunContinuationsAsynchronously);
            }
        }

        public Task<IReadOnlyList<MaxioProduct>> ListActiveProductsAsync(CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _productCalls);
            // This is the configured family's active product list, not a global product catalogue.
            return Task.FromResult<IReadOnlyList<MaxioProduct>>(new[] { _product });
        }

        public Task<MaxioCustomer?> LookupCustomerAsync(string reference, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _customerLookups);
            lock (_gate) return Task.FromResult(_customers.GetValueOrDefault(reference));
        }

        public Task<MaxioCustomer> GetCustomerAsync(long id, CancellationToken cancellationToken = default)
        {
            lock (_gate) return Task.FromResult(_customers.Values.Single(customer => customer.Id == id));
        }

        public Task<MaxioCustomer> CreateCustomerAsync(MaxioCreateCustomer customer, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _customerPosts);
            lock (_gate)
            {
                if (!_customers.TryGetValue(customer.Reference, out var created))
                {
                    created = new MaxioCustomer { Id = ++_nextCustomerId, Reference = customer.Reference, Email = customer.Email };
                    _customers.Add(customer.Reference, created);
                }
                return Task.FromResult(created);
            }
        }

        public async Task<MaxioSubscription> CreateSubscriptionAsync(long customerId, string productHandle, string reference, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _subscriptionPosts);
            PostStarted.TrySetResult(true);
            if (BlockSubscriptionPost) await ReleasePost.Task.WaitAsync(cancellationToken);
            MaxioSubscription subscription;
            lock (_gate)
            {
                subscription = new MaxioSubscription
                {
                    Id = ++_nextSubscriptionId, Customer = _customers.Values.Single(customer => customer.Id == customerId),
                    Product = _product, Reference = reference, State = "active", ProductPriceInCents = _product.PriceInCents, Currency = "USD"
                };
                _subscriptions.Add(subscription.Id, subscription);
            }
            if (LoseSubscriptionResponse) throw new InvalidOperationException("Simulated lost response after remote commit.");
            return subscription;
        }

        public Task<IReadOnlyList<MaxioSubscription>> ListCustomerSubscriptionsAsync(long customerId, CancellationToken cancellationToken = default)
        {
            lock (_gate)
                return Task.FromResult<IReadOnlyList<MaxioSubscription>>(_subscriptions.Values.Where(s => s.Customer?.Id == customerId).ToArray());
        }

        public Task<MaxioSubscription> GetSubscriptionAsync(long id, CancellationToken cancellationToken = default)
        {
            lock (_gate) return Task.FromResult(_subscriptions[id]);
        }
    }
}
