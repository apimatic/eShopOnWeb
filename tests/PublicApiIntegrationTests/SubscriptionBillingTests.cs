using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests;

[TestClass]
public class SubscriptionBillingTests
{
    private const string Product = "test-plan";
    private static readonly ApplicationUser User = new() { Id = "user-1", Email = "user@example.invalid" };
    private const string Site = "{\"site\":{\"test\":true,\"subdomain\":\"test\",\"currency\":\"USD\",\"relationship_invoicing_enabled\":false}}";
    private const string Products = "[{\"product\":{\"handle\":\"test-plan\",\"name\":\"Test plan\",\"price_in_cents\":1200,\"interval\":1,\"interval_unit\":\"month\",\"require_credit_card\":false}}]";

    [TestMethod]
    public async Task ConcurrentCustomerSubmissionsClaimBeforeSending()
    {
        var entered = Signal();
        var release = Signal();
        string? customerReference = null;
        using var test = new BillingHarness();
        test.Handler.Reply(HttpMethod.Get, Site);
        test.Handler.Reply(HttpMethod.Get, Products);
        test.Handler.NotFound();
        test.Handler.Enqueue(HttpMethod.Post, async body =>
        {
            customerReference = Field(body, "customer", "reference");
            Assert.AreEqual(User.Email, Field(body, "customer", "email"));
            entered.TrySetResult(true);
            await release.Task.WaitAsync(TimeSpan.FromSeconds(10));
            return Customer(customerReference);
        });
        test.Handler.Reply(HttpMethod.Get, Site);
        test.Handler.Reply(HttpMethod.Get, Products);
        test.Handler.NotFound();
        test.Handler.NotFound();
        test.Handler.Enqueue(HttpMethod.Post, body => Task.FromResult(SubscriptionFromWrite(body)));

        using var firstDb = test.Context();
        using var secondDb = test.Context();
        var first = test.Service(firstDb).Subscribe(User, Product, CancellationToken.None);
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            var second = await test.Service(secondDb).Subscribe(User, Product, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10));
            Assert.IsTrue(second.Pending);
            Assert.AreEqual(1, test.Handler.PostCount);
            using var snapshot = test.Context();
            var claim = await snapshot.SubscriptionClaims.SingleAsync();
            Assert.AreEqual("customer", claim.Kind);
            Assert.AreEqual("Pending", claim.State);
        }
        finally { release.TrySetResult(true); }

        var result = await first.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.IsFalse(result.Pending);
        Assert.AreEqual(2, test.Handler.PostCount);
        Assert.IsNotNull(customerReference);
        using var verify = test.Context();
        Assert.AreEqual(2, await verify.SubscriptionClaims.CountAsync(c => c.State == "Complete"));
        test.Handler.AssertConsumed();
    }

    [TestMethod]
    public async Task ConcurrentSubscriptionSubmissionsSendOnlyOneSubscriptionWrite()
    {
        var entered = Signal();
        var release = Signal();
        string? customerReference = null;
        using var test = new BillingHarness();
        test.Handler.Reply(HttpMethod.Get, Site);
        test.Handler.Reply(HttpMethod.Get, Products);
        test.Handler.NotFound();
        test.Handler.Enqueue(HttpMethod.Post, body =>
        {
            customerReference = Field(body, "customer", "reference");
            return Task.FromResult(Customer(customerReference));
        });
        test.Handler.NotFound();
        test.Handler.Enqueue(HttpMethod.Post, async body =>
        {
            entered.TrySetResult(true);
            await release.Task.WaitAsync(TimeSpan.FromSeconds(10));
            return SubscriptionFromWrite(body);
        });
        test.Handler.Reply(HttpMethod.Get, Site);
        test.Handler.Reply(HttpMethod.Get, Products);
        test.Handler.Enqueue(HttpMethod.Get, _ => Task.FromResult(Customer(customerReference!)));
        test.Handler.NotFound();

        using var firstDb = test.Context();
        using var secondDb = test.Context();
        var first = test.Service(firstDb).Subscribe(User, Product, CancellationToken.None);
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            var second = await test.Service(secondDb).Subscribe(User, Product, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10));
            Assert.IsTrue(second.Pending);
            Assert.AreEqual(2, test.Handler.PostCount, "Only one customer and one subscription POST may be sent.");
            using var snapshot = test.Context();
            var claim = await snapshot.SubscriptionClaims.SingleAsync(c => c.Kind == "subscription");
            Assert.AreEqual("Pending", claim.State);
        }
        finally { release.TrySetResult(true); }

        var result = await first.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.IsFalse(result.Pending);
        Assert.AreEqual(77, result.Subscription!.Id);
        using var verify = test.Context();
        Assert.AreEqual(2, await verify.SubscriptionClaims.CountAsync(c => c.State == "Complete"));
        test.Handler.AssertConsumed();
    }

    [TestMethod]
    public async Task InMemoryStoreRejectsConcurrentClaimsWithSamePrimaryKey()
    {
        using var test = new BillingHarness();
        var start = Signal();
        var ready = new CountdownEvent(12);
        var attempts = Enumerable.Range(0, 12).Select(_ => Task.Run(async () =>
        {
            using var db = test.Context();
            db.SubscriptionClaims.Add(new SubscriptionClaim { Id = "same-key", Kind = "customer", UserId = "user", Reference = "ref" });
            ready.Signal();
            await start.Task;
            try { await db.SaveChangesAsync(); return true; }
            catch (Exception ex) when (ex is DbUpdateException || ex is ArgumentException || ex is InvalidOperationException) { return false; }
        })).ToArray();
        try { Assert.IsTrue(ready.Wait(TimeSpan.FromSeconds(10))); }
        finally { start.TrySetResult(true); }
        var successes = await Task.WhenAll(attempts).WaitAsync(TimeSpan.FromSeconds(10));
        Assert.AreEqual(1, successes.Count(x => x));
        using var verify = test.Context();
        Assert.AreEqual(1, await verify.SubscriptionClaims.CountAsync());
    }

    [TestMethod]
    public async Task CustomerTransportLossRemainsUnknownAndRetryDoesNotWriteAgain()
    {
        string? reference = null;
        using var test = new BillingHarness();
        test.Handler.Reply(HttpMethod.Get, Site);
        test.Handler.Reply(HttpMethod.Get, Products);
        test.Handler.NotFound();
        test.Handler.Enqueue(HttpMethod.Post, body =>
        {
            reference = Field(body, "customer", "reference");
            throw new HttpRequestException("simulated connection loss after acceptance");
        });
        test.Handler.NotFound(); // immediate reconciliation cannot yet see the write
        test.Handler.Reply(HttpMethod.Get, Site);
        test.Handler.Reply(HttpMethod.Get, Products);
        test.Handler.NotFound(); // a caller retry must not send another POST
        test.Handler.Reply(HttpMethod.Get, Site); // recovery verifies the site again
        test.Handler.Enqueue(HttpMethod.Get, _ => Task.FromResult(Customer(reference!)));

        using (var db = test.Context())
        {
            var result = await test.Service(db).Subscribe(User, Product, CancellationToken.None);
            Assert.IsTrue(result.Pending);
            var claim = await db.SubscriptionClaims.SingleAsync();
            Assert.AreEqual("Unknown", claim.State);
            Assert.IsNull(claim.ProviderId);
        }
        using (var db = test.Context())
        {
            var retry = await test.Service(db).Subscribe(User, Product, CancellationToken.None);
            Assert.IsTrue(retry.Pending);
            Assert.AreEqual(1, test.Handler.PostCount);
        }
        using (var db = test.Context())
        {
            var claim = await db.SubscriptionClaims.SingleAsync();
            await test.Service(db).Reconcile(claim, CancellationToken.None);
            Assert.AreEqual("Complete", claim.State);
            Assert.AreEqual(42, claim.ProviderId);
        }
        Assert.AreEqual(1, test.Handler.PostCount);
        var requests = test.Handler.Uris.ToArray();
        foreach (var index in new[] { 2, 4, 7, 9 })
            StringAssert.Contains(Uri.UnescapeDataString(requests[index].ToString()), reference!);
        test.Handler.AssertConsumed();
    }

    [TestMethod]
    public async Task SubscriptionTransportLossReconcilesMatchingWriteWithoutResending()
    {
        string? customerReference = null;
        string? subscriptionReference = null;
        using var test = new BillingHarness();
        test.Handler.Reply(HttpMethod.Get, Site);
        test.Handler.Reply(HttpMethod.Get, Products);
        test.Handler.NotFound();
        test.Handler.Enqueue(HttpMethod.Post, body =>
        {
            customerReference = Field(body, "customer", "reference");
            return Task.FromResult(Customer(customerReference));
        });
        test.Handler.NotFound();
        test.Handler.Enqueue(HttpMethod.Post, body =>
        {
            subscriptionReference = Field(body, "subscription", "reference");
            Assert.AreEqual(customerReference, Field(body, "subscription", "customer_reference"));
            Assert.AreEqual(Product, Field(body, "subscription", "product_handle"));
            throw new HttpRequestException("simulated connection loss after acceptance");
        });
        test.Handler.Enqueue(HttpMethod.Get, _ => Task.FromResult(Subscription(customerReference!, subscriptionReference!, Product)));

        using var db = test.Context();
        var result = await test.Service(db).Subscribe(User, Product, CancellationToken.None);
        Assert.IsFalse(result.Pending);
        Assert.AreEqual(77, result.Subscription!.Id);
        var claim = await db.SubscriptionClaims.SingleAsync(c => c.Kind == "subscription");
        Assert.AreEqual("Complete", claim.State);
        Assert.AreEqual(77, claim.ProviderId);
        Assert.AreEqual(subscriptionReference, claim.Reference);
        Assert.AreEqual(2, test.Handler.PostCount);
        var requests = test.Handler.Uris.ToArray();
        foreach (var index in new[] { 4, 6 })
            StringAssert.Contains(Uri.UnescapeDataString(requests[index].ToString()), subscriptionReference!);
        test.Handler.AssertConsumed();
    }

    [TestMethod]
    public async Task UnknownSubscriptionStaysBlockedUntilMatchingRecovery()
    {
        string? customerReference = null;
        string? subscriptionReference = null;
        using var test = new BillingHarness();
        test.Handler.Reply(HttpMethod.Get, Site);
        test.Handler.Reply(HttpMethod.Get, Products);
        test.Handler.NotFound();
        test.Handler.Enqueue(HttpMethod.Post, body =>
        {
            customerReference = Field(body, "customer", "reference");
            return Task.FromResult(Customer(customerReference));
        });
        test.Handler.NotFound();
        test.Handler.Enqueue(HttpMethod.Post, body =>
        {
            subscriptionReference = Field(body, "subscription", "reference");
            throw new HttpRequestException("simulated lost response");
        });
        test.Handler.NotFound(); // immediate reconciliation misses the write
        test.Handler.Reply(HttpMethod.Get, Site);
        test.Handler.Reply(HttpMethod.Get, Products);
        test.Handler.Enqueue(HttpMethod.Get, _ => Task.FromResult(Customer(customerReference!)));
        test.Handler.NotFound(); // a second submission must not send another POST
        test.Handler.Reply(HttpMethod.Get, Site);
        test.Handler.Enqueue(HttpMethod.Get, _ => Task.FromResult(Subscription(customerReference!, subscriptionReference!, "wrong-product")));
        test.Handler.Reply(HttpMethod.Get, Site);
        test.Handler.Enqueue(HttpMethod.Get, _ => Task.FromResult(Subscription(customerReference!, subscriptionReference!, Product)));

        using (var db = test.Context())
        {
            var result = await test.Service(db).Subscribe(User, Product, CancellationToken.None);
            Assert.IsTrue(result.Pending);
            Assert.AreEqual("Unknown", (await db.SubscriptionClaims.SingleAsync(c => c.Kind == "subscription")).State);
        }
        using (var db = test.Context())
        {
            var retry = await test.Service(db).Subscribe(User, Product, CancellationToken.None);
            Assert.IsTrue(retry.Pending);
            Assert.AreEqual(2, test.Handler.PostCount);
        }
        using (var db = test.Context())
        {
            var claim = await db.SubscriptionClaims.SingleAsync(c => c.Kind == "subscription");
            var problem = await Assert.ThrowsExceptionAsync<BillingProblem>(() => test.Service(db).Reconcile(claim, CancellationToken.None));
            Assert.AreEqual(502, problem.Status);
            Assert.AreEqual("Unknown", claim.State);
            Assert.IsNull(claim.ProviderId);
        }
        using (var db = test.Context())
        {
            var claim = await db.SubscriptionClaims.SingleAsync(c => c.Kind == "subscription");
            Assert.AreEqual("Unknown", claim.State);
            await test.Service(db).Reconcile(claim, CancellationToken.None);
            Assert.AreEqual("Complete", claim.State);
            Assert.AreEqual(77, claim.ProviderId);
        }
        Assert.AreEqual(2, test.Handler.PostCount);
        test.Handler.AssertConsumed();
    }

    [TestMethod]
    public async Task UnverifiedSandboxAndUnlistedProductAreRejectedBeforeWrites()
    {
        using var test = new BillingHarness();
        test.Handler.Reply(HttpMethod.Get, "{\"site\":{\"test\":false,\"subdomain\":\"test\"}}");
        test.Handler.Reply(HttpMethod.Get, Site);
        test.Handler.Reply(HttpMethod.Get, Products);
        using var db = test.Context();
        var service = test.Service(db);
        var sandbox = await Assert.ThrowsExceptionAsync<BillingProblem>(() => service.Subscribe(User, Product, CancellationToken.None));
        Assert.AreEqual(503, sandbox.Status);
        var product = await Assert.ThrowsExceptionAsync<BillingProblem>(() => service.Subscribe(User, "not-offered", CancellationToken.None));
        Assert.AreEqual(400, product.Status);
        Assert.AreEqual(0, test.Handler.PostCount);
        Assert.AreEqual(0, await db.SubscriptionClaims.CountAsync());
        test.Handler.AssertConsumed();
    }

    [TestMethod]
    public async Task SubscriptionRoutesRejectAnonymousRequestsWithoutContactingProvider()
    {
        var handler = new ScriptedHandler();
        using var sdk = new BillingSdk(new MaxioSettings { ApiKey = "test-only", Subdomain = "test", ProductFamilyHandle = "family", BaseUrl = "https://billing.invalid" }, handler);
        using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder => builder.ConfigureServices(services =>
        {
            services.RemoveAll<BillingSdk>();
            services.AddSingleton(sdk);
        }));
        using var client = factory.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });
        using var plans = await client.GetAsync("/api/subscription-plans");
        using var mine = await client.GetAsync("/api/my-subscriptions");
        using var subscribe = await client.PostAsync("/api/subscriptions", new StringContent("{\"productHandle\":\"test-plan\"}", Encoding.UTF8, "application/json"));
        Assert.AreEqual(HttpStatusCode.Unauthorized, plans.StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, mine.StatusCode);
        Assert.AreEqual(HttpStatusCode.Unauthorized, subscribe.StatusCode);
        Assert.AreEqual(0, handler.Uris.Count);
    }

    [TestMethod]
    public async Task SiteIdentityMismatchFailsBeforeProductsAndWrites()
    {
        using var test = new BillingHarness();
        test.Handler.Reply(HttpMethod.Get, "{\"site\":{\"test\":true,\"subdomain\":\"wrong-site\",\"relationship_invoicing_enabled\":false}}");
        using var db = test.Context();
        var error = await Assert.ThrowsExceptionAsync<BillingProblem>(() => test.Service(db).Subscribe(User, Product, CancellationToken.None));
        Assert.AreEqual(503, error.Status);
        Assert.AreEqual(0, test.Handler.PostCount);
        Assert.AreEqual(0, await db.SubscriptionClaims.CountAsync());
        test.Handler.AssertConsumed();
    }

    [TestMethod]
    public async Task MalformedCustomerSuccessIsUnknownAndReconciledRatherThanResent()
    {
        using var test = new BillingHarness();
        test.Handler.Reply(HttpMethod.Get, Site);
        test.Handler.Reply(HttpMethod.Get, Products);
        test.Handler.NotFound();
        test.Handler.Reply(HttpMethod.Post, "{}"); // required customer envelope is absent
        test.Handler.NotFound();
        using var db = test.Context();
        var result = await test.Service(db).Subscribe(User, Product, CancellationToken.None);
        Assert.IsTrue(result.Pending);
        var claim = await db.SubscriptionClaims.SingleAsync();
        Assert.AreEqual("Unknown", claim.State);
        Assert.IsNull(claim.ProviderId);
        Assert.AreEqual(1, test.Handler.PostCount);
        test.Handler.AssertConsumed();
    }

    [TestMethod]
    public async Task ProductPaginationFiltersArchivedAndMissingHandles()
    {
        using var test = new BillingHarness();
        var fullPage = "[" + string.Join(",", Enumerable.Repeat("{\"product\":{\"handle\":\"test-plan\",\"require_credit_card\":false}}", 200)) + "]";
        test.Handler.Reply(HttpMethod.Get, fullPage);
        test.Handler.Reply(HttpMethod.Get, "[{\"product\":{\"handle\":\"another\",\"require_credit_card\":false}},{\"product\":{\"handle\":\"old\",\"require_credit_card\":false,\"archived_at\":\"2024-01-01T00:00:00Z\"}},{\"product\":{\"name\":\"missing handle\",\"require_credit_card\":false}},{\"product\":{\"handle\":\"payment-needed\",\"require_credit_card\":true}},{\"product\":{\"handle\":\"payment-unknown\"}}]");
        var result = await test.Gateway().Products(CancellationToken.None);
        Assert.IsFalse(result.IsPartial);
        Assert.IsNull(result.ContinuationPage);
        Assert.AreEqual(201, result.Items.Count);
        Assert.IsTrue(result.Items.Any(p => p.Handle == "another"));
        Assert.IsFalse(result.Items.Any(p => p.Handle == "old" || p.Handle == "payment-needed" || p.Handle == "payment-unknown"));
        var uris = test.Handler.Uris.ToArray();
        Assert.AreEqual(2, uris.Length);
        StringAssert.Contains(uris[0].Query, "page=1");
        StringAssert.Contains(uris[1].Query, "page=2");
        StringAssert.Contains(uris[0].Query, "per_page=200");
        test.Handler.AssertConsumed();
    }

    [TestMethod]
    public async Task ProductListCanResumeAtReturnedPage()
    {
        using var test = new BillingHarness();
        test.Handler.Reply(HttpMethod.Get, Products);
        var result = await test.Gateway().Products(CancellationToken.None, 101);
        Assert.IsFalse(result.IsPartial);
        StringAssert.Contains(test.Handler.Uris.Single().Query, "page=101");
        test.Handler.AssertConsumed();
    }

    [TestMethod]
    public async Task IncompleteProductListPreventsClaimsAndWrites()
    {
        using var test = new BillingHarness();
        test.Handler.Reply(HttpMethod.Get, Site);
        var fullPage = "[" + string.Join(",", Enumerable.Repeat("{\"product\":{\"handle\":\"test-plan\",\"require_credit_card\":false}}", 200)) + "]";
        for (var page = 0; page < 100; page++) test.Handler.Reply(HttpMethod.Get, fullPage);
        using var db = test.Context();
        var error = await Assert.ThrowsExceptionAsync<BillingProblem>(() => test.Service(db).Subscribe(User, Product, CancellationToken.None));
        Assert.AreEqual(503, error.Status);
        Assert.AreEqual(101, test.Handler.Uris.Count);
        Assert.AreEqual(0, test.Handler.PostCount);
        Assert.AreEqual(0, await db.SubscriptionClaims.CountAsync());
        test.Handler.AssertConsumed();
    }

    [TestMethod]
    public async Task SubscriptionListDoesNotTrustProviderCustomerFilter()
    {
        using var test = new BillingHarness();
        test.Handler.Reply(HttpMethod.Get, "[{\"subscription\":{\"id\":1,\"customer\":{\"id\":42}}},{\"subscription\":{\"id\":2,\"customer\":{\"id\":43}}},{\"subscription\":{\"id\":3}}]");
        var result = await test.Gateway().Subscriptions(42, CancellationToken.None);
        Assert.IsFalse(result.IsPartial);
        Assert.AreEqual(1, result.Items.Count);
        Assert.AreEqual(1, result.Items[0].Id);
        Assert.AreEqual(0, test.Handler.PostCount);
        test.Handler.AssertConsumed();
    }

    private static TaskCompletionSource<bool> Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);
    private static string Field(string body, string envelope, string field)
    {
        using var document = JsonDocument.Parse(body);
        return document.RootElement.GetProperty(envelope).GetProperty(field).GetString()!;
    }
    private static HttpResponseMessage Customer(string reference) => Json(new { customer = new { id = 42, reference } });
    private static HttpResponseMessage Subscription(string customerReference, string reference, string product) => Json(new
    {
        subscription = new { id = 77, reference, customer = new { id = 42, reference = customerReference }, product = new { handle = product }, state = "active", currency = "USD", product_price_in_cents = 1200 }
    });
    private static HttpResponseMessage SubscriptionFromWrite(string body) => Subscription(Field(body, "subscription", "customer_reference"), Field(body, "subscription", "reference"), Field(body, "subscription", "product_handle"));
    private static HttpResponseMessage Json(object value) => Response(HttpStatusCode.OK, JsonSerializer.Serialize(value));
    private static HttpResponseMessage Response(HttpStatusCode status, string body) => new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    private sealed class BillingHarness : IDisposable
    {
        private readonly string _database = Guid.NewGuid().ToString();
        private readonly InMemoryDatabaseRoot _root = new();
        private readonly MaxioSettings _settings = new() { ApiKey = "test-only", Subdomain = "test", ProductFamilyHandle = "family", BaseUrl = "https://billing.invalid" };
        private readonly BillingSdk _sdk;
        public ScriptedHandler Handler { get; } = new();
        public BillingHarness()
        {
            _sdk = new BillingSdk(_settings, Handler);
        }
        public CatalogContext Context() => new(new DbContextOptionsBuilder<CatalogContext>().UseInMemoryDatabase(_database, _root).Options);
        public BillingGateway Gateway() => new(_sdk, _settings);
        public SubscriptionService Service(CatalogContext db) => new(db, Gateway(), _settings, new TestEnvironment(), NullLogger<SubscriptionService>.Instance);
        public void Dispose() => _sdk.Dispose();
    }

    private sealed class TestEnvironment : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = Environments.Development;
        public string ApplicationName { get; set; } = "BillingTests";
        public string ContentRootPath { get; set; } = ".";
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }

    private sealed class ScriptedHandler : HttpMessageHandler
    {
        private readonly ConcurrentQueue<(HttpMethod Method, Func<string, Task<HttpResponseMessage>> Respond)> _steps = new();
        private int _posts;
        public ConcurrentQueue<Uri> Uris { get; } = new();
        public int PostCount => Volatile.Read(ref _posts);
        public void Enqueue(HttpMethod method, Func<string, Task<HttpResponseMessage>> respond) => _steps.Enqueue((method, respond));
        public void Reply(HttpMethod method, string body) => Enqueue(method, _ => Task.FromResult(Response(HttpStatusCode.OK, body)));
        public void NotFound() => Enqueue(HttpMethod.Get, _ => Task.FromResult(Response(HttpStatusCode.NotFound, "{}")));
        public void AssertConsumed() => Assert.IsTrue(_steps.IsEmpty, "Not all expected SDK requests were sent.");
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.Method == HttpMethod.Post) Interlocked.Increment(ref _posts);
            Uris.Enqueue(request.RequestUri!);
            Assert.IsTrue(_steps.TryDequeue(out var step), $"Unexpected {request.Method} request.");
            Assert.AreEqual(step.Method, request.Method);
            var body = request.Content == null ? "" : await request.Content.ReadAsStringAsync(cancellationToken);
            var response = await step.Respond(body);
            response.RequestMessage = request;
            return response;
        }
    }
}
