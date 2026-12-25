using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling.Core.Exceptions;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.PublicApi.Subscriptions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests;

[TestClass]
public class SubscriptionIntegrationTests
{
    private const string Plan = "offered-plan";
    private const int CustomerId = 41;
    private const int SubscriptionId = 99;
    private static readonly SubscribeRequest Request = new(Plan, "First", "Last");
    private static ApplicationUser User(string id = "user-1") => new() { Id = id, Email = "test@example.com" };

    [TestMethod]
    public async Task FullCatalogAtPageCapIsPartialAndCannotAuthorizeAWrite()
    {
        var provider = new ProviderStub { FullPlanPages = true };
        using var harness = new BillingHarness(provider);
        var plans = await harness.Gateway.PlansAsync(default);
        Assert.IsTrue(plans.IsPartial);
        Assert.AreEqual(100, provider.Requests.Count(r => r.Method == HttpMethod.Get));
        await using var context = new AppIdentityDbContext(Database());
        await Assert.ThrowsExceptionAsync<InvalidOperationException>(() => Service(context, harness.Gateway).SubscribeAsync(User(), Request, default));
        Assert.AreEqual(0, provider.PostCount("Customer"));
        Assert.AreEqual(0, provider.PostCount("Subscription"));
    }

    [TestMethod]
    public async Task ExplicitBaseUrlIsUsedForProviderRequests()
    {
        var provider = new ProviderStub();
        using var harness = new BillingHarness(provider, "http://localhost:12345/custom-prefix");
        var plans = await harness.Gateway.PlansAsync(default);
        Assert.IsFalse(plans.IsPartial);
        var sent = provider.Requests.Single();
        Assert.AreEqual("http://localhost:12345", sent.Authority);
        StringAssert.StartsWith(sent.Path, "/custom-prefix/product_families/");
    }

    [TestMethod]
    [DataRow("Maxio:ApiKey")]
    [DataRow("Maxio:Subdomain")]
    [DataRow("Maxio:ProductFamilyHandle")]
    public void BlankRequiredConfigurationFailsAtRegistration(string missingKey)
    {
        var values = new Dictionary<string, string?>
        {
            ["Maxio:ApiKey"] = "fake-key",
            ["Maxio:Subdomain"] = "fake-site",
            ["Maxio:ProductFamilyHandle"] = "fake-family"
        };
        values[missingKey] = " ";
        var config = new ConfigurationBuilder().AddInMemoryCollection(values).Build();
        var error = Assert.ThrowsException<InvalidOperationException>(() => new ServiceCollection().AddSubscriptionBilling(config, new TestEnvironment()));
        StringAssert.Contains(error.Message, missingKey);
    }

    [TestMethod]
    [DataRow("Customer")]
    [DataRow("Subscription")]
    public async Task ConnectionFailureLeavesClaimPendingUntilPositiveLookup(string failedKind)
    {
        var provider = new ProviderStub { FailPost = failedKind };
        var options = Database();
        using var harness = new BillingHarness(provider);
        var gateway = harness.Gateway;

        await using (var context = new AppIdentityDbContext(options))
        {
            var service = Service(context, gateway);
            await Assert.ThrowsExceptionAsync<SdkConnectionException>(() => service.SubscribeAsync(User(), Request, default));
        }

        // New contexts model a fresh request / recovery scope and prove the claim was saved,
        // not merely retained in the first DbContext's change tracker.
        BillingClaim pending;
        await using (var context = new AppIdentityDbContext(options))
        {
            pending = await context.BillingClaims.SingleAsync(c => c.Kind == failedKind);
            Assert.AreEqual("Pending", pending.State);
            Assert.IsNull(pending.ProviderId);
            var posts = provider.PostCount(failedKind);
            Assert.AreEqual(1, posts);
            Assert.AreEqual(pending.Reference, provider.PostReference(failedKind));

            // Neither a later negative lookup nor another submission may re-send the write.
            var service = Service(context, gateway);
            await service.ReconcileAsync(default);
            Assert.IsTrue((await service.SubscribeAsync(User(), Request, default)).Pending);
            Assert.AreEqual(posts, provider.PostCount(failedKind));
        }

        provider.LookupFound = failedKind;
        await using (var context = new AppIdentityDbContext(options))
        {
            await Service(context, gateway).ReconcileAsync(default);
        }
        await using (var context = new AppIdentityDbContext(options))
        {
            var resolved = await context.BillingClaims.SingleAsync(c => c.Id == pending.Id);
            Assert.AreEqual("Completed", resolved.State);
            Assert.AreEqual(failedKind == "Customer" ? CustomerId : SubscriptionId, resolved.ProviderId);
            Assert.AreEqual(1, provider.PostCount(failedKind));
            Assert.IsTrue(provider.SawLookup(failedKind, pending.Reference));
        }
    }

    [TestMethod]
    [DataRow("Customer")]
    [DataRow("Subscription")]
    public async Task ConcurrentDuplicateClaimCannotDispatchAnotherWrite(string blockedKind)
    {
        var provider = new ProviderStub { BlockPost = blockedKind };
        var options = Database();
        using var harness = new BillingHarness(provider);
        var gateway = harness.Gateway;
        if (blockedKind == "Subscription") await SeedCustomer(options);

        await using var firstContext = new AppIdentityDbContext(options);
        await using var secondContext = new AppIdentityDbContext(options);
        var first = Service(firstContext, gateway).SubscribeAsync(User(), Request, default);
        try
        {
            // The winner is inside the outgoing POST, so a second attempt overlaps it.
            await provider.PostEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            await using (var check = new AppIdentityDbContext(options))
            {
                var claim = await check.BillingClaims.SingleAsync(c => c.Kind == blockedKind);
                Assert.AreEqual("Pending", claim.State);
                Assert.IsNull(claim.ProviderId);
            }
            var duplicate = await Service(secondContext, gateway).SubscribeAsync(User(), Request, default)
                .WaitAsync(TimeSpan.FromSeconds(10));
            Assert.IsTrue(duplicate.Pending);
            Assert.AreEqual(1, provider.PostCount(blockedKind));
        }
        finally
        {
            provider.ReleasePost.TrySetResult(true);
        }
        await first.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.AreEqual(1, provider.PostCount(blockedKind));
    }

    [TestMethod]
    [DataRow(null, "remittance")]
    [DataRow("invoice", "invoice")]
    public async Task CollectionMethodIsSerializedAndStored(string? requestedMethod, string expectedMethod)
    {
        // The response reports a different provider value to ensure the view is not
        // populated merely by echoing the requested collection method.
        var provider = new ProviderStub { ResponseCollectionMethod = "automatic" };
        var options = Database();
        using var harness = new BillingHarness(provider);
        await using (var context = new AppIdentityDbContext(options))
        {
            var result = await Service(context, harness.Gateway).SubscribeAsync(
                User(), new SubscribeRequest(Plan, "First", "Last", requestedMethod), default);
            Assert.IsFalse(result.Pending);
            Assert.IsNotNull(result.Subscription);
            Assert.AreEqual("automatic", result.Subscription.CollectionMethod);
        }
        Assert.AreEqual(1, provider.PostCount("Subscription"));
        using var body = JsonDocument.Parse(provider.PostBody("Subscription"));
        var subscription = body.RootElement.GetProperty("subscription");
        Assert.AreEqual(expectedMethod, subscription.GetProperty("payment_collection_method").GetString());
        Assert.AreEqual(Plan, subscription.GetProperty("product_handle").GetString());
        Assert.AreEqual(CustomerId, subscription.GetProperty("customer_id").GetInt32());
        await using var verify = new AppIdentityDbContext(options);
        var claim = await verify.BillingClaims.SingleAsync(c => c.Kind == "Subscription");
        Assert.AreEqual(expectedMethod, claim.CollectionMethod);
        Assert.AreEqual("Completed", claim.State);
    }

    [TestMethod]
    [DataRow("")]
    [DataRow("automatic")]
    [DataRow("prepaid")]
    [DataRow("INVOICE")]
    [DataRow("unknown")]
    public async Task UnsupportedCollectionMethodIsRejectedBeforeClaimsOrProviderCalls(string method)
    {
        var provider = new ProviderStub();
        var options = Database();
        using var harness = new BillingHarness(provider);
        await using var context = new AppIdentityDbContext(options);
        await Assert.ThrowsExceptionAsync<ArgumentException>(() => Service(context, harness.Gateway).SubscribeAsync(
            User(), new SubscribeRequest(Plan, "First", "Last", method), default));
        Assert.AreEqual(0, await context.BillingClaims.CountAsync());
        Assert.AreEqual(0, provider.Requests.Count);
    }

    [TestMethod]
    [DataRow("remittance", "invoice", false)]
    [DataRow("invoice", "remittance", false)]
    [DataRow("remittance", "invoice", true)]
    [DataRow("invoice", "remittance", true)]
    public async Task ConflictingCollectionMethodIsRejectedWithoutAnotherWrite(string original, string conflicting, bool pending)
    {
        var provider = new ProviderStub { FailPost = pending ? "Subscription" : null };
        var options = Database();
        using var harness = new BillingHarness(provider);
        await using (var context = new AppIdentityDbContext(options))
        {
            var first = Service(context, harness.Gateway).SubscribeAsync(
                User(), new SubscribeRequest(Plan, "First", "Last", original), default);
            if (pending) await Assert.ThrowsExceptionAsync<SdkConnectionException>(() => first);
            else Assert.IsFalse((await first).Pending);
        }
        Assert.AreEqual(1, provider.PostCount("Subscription"));
        await using (var context = new AppIdentityDbContext(options))
        {
            await Assert.ThrowsExceptionAsync<BillingConflictException>(() => Service(context, harness.Gateway).SubscribeAsync(
                User(), new SubscribeRequest(Plan, "First", "Last", conflicting), default));
        }
        Assert.AreEqual(1, provider.PostCount("Subscription"));
        Assert.AreEqual(1, provider.PostCount("Customer"));
        await using var verify = new AppIdentityDbContext(options);
        var claim = await verify.BillingClaims.SingleAsync(c => c.Kind == "Subscription");
        Assert.AreEqual(original, claim.CollectionMethod);
        Assert.AreEqual(pending ? "Pending" : "Completed", claim.State);
        Assert.IsFalse(provider.SawLookup("Subscription", claim.Reference));
    }

    [TestMethod]
    [DataRow(null, "remittance")]
    [DataRow("remittance", null)]
    public async Task ExplicitAndDefaultRemittanceShareTheSameClaim(string? firstMethod, string? repeatMethod)
    {
        var provider = new ProviderStub();
        var options = Database();
        using var harness = new BillingHarness(provider);
        await using (var context = new AppIdentityDbContext(options))
        {
            var result = await Service(context, harness.Gateway).SubscribeAsync(
                User(), new SubscribeRequest(Plan, "First", "Last", firstMethod), default);
            Assert.IsFalse(result.Pending);
        }
        provider.LookupFound = "Subscription";
        await using (var context = new AppIdentityDbContext(options))
        {
            var result = await Service(context, harness.Gateway).SubscribeAsync(
                User(), new SubscribeRequest(Plan, "First", "Last", repeatMethod), default);
            Assert.IsFalse(result.Pending);
            Assert.AreEqual(SubscriptionId, result.Subscription!.Id);
        }
        Assert.AreEqual(1, provider.PostCount("Subscription"));
    }

    [TestMethod]
    public async Task UnofferedPlanIsRejectedBeforeClaimsOrWrites()
    {
        var provider = new ProviderStub();
        var options = Database();
        using var harness = new BillingHarness(provider);
        await using var context = new AppIdentityDbContext(options);
        await Assert.ThrowsExceptionAsync<ArgumentException>(() => Service(context, harness.Gateway).SubscribeAsync(
            User(), new SubscribeRequest("spoofed-plan", "First", "Last"), default));
        Assert.AreEqual(0, await context.BillingClaims.CountAsync());
        Assert.AreEqual(0, provider.PostCount("Customer"));
        Assert.AreEqual(0, provider.PostCount("Subscription"));
    }

    [TestMethod]
    [DataRow(true, false)]
    [DataRow(false, true)]
    public async Task RecoveryRejectsSubscriptionWithWrongCustomerOrPlan(bool wrongCustomer, bool wrongPlan)
    {
        var provider = new ProviderStub { FailPost = "Subscription" };
        var options = Database();
        using var harness = new BillingHarness(provider);
        var gateway = harness.Gateway;
        await using (var context = new AppIdentityDbContext(options))
            await Assert.ThrowsExceptionAsync<SdkConnectionException>(() => Service(context, gateway).SubscribeAsync(User(), Request, default));

        provider.LookupFound = "Subscription";
        provider.WrongCustomer = wrongCustomer;
        provider.WrongPlan = wrongPlan;
        await using (var context = new AppIdentityDbContext(options))
            await Service(context, gateway).ReconcileAsync(default);
        await using (var context = new AppIdentityDbContext(options))
        {
            var claim = await context.BillingClaims.SingleAsync(c => c.Kind == "Subscription");
            Assert.AreEqual("Pending", claim.State);
            Assert.IsNull(claim.ProviderId);
            Assert.AreEqual(1, provider.PostCount("Subscription"));
        }
    }

    [TestMethod]
    public async Task AnotherUserCannotReadTheFirstUsersCustomerMapping()
    {
        var provider = new ProviderStub();
        var options = Database();
        await SeedCustomer(options);
        using var harness = new BillingHarness(provider);
        await using var context = new AppIdentityDbContext(options);
        var result = await Service(context, harness.Gateway).MineAsync(User("user-2"), default);
        Assert.IsFalse(result.CustomerPending);
        Assert.AreEqual(0, result.Subscriptions.Count);
        Assert.AreEqual(0, provider.Requests.Count);
    }

    private static DbContextOptions<AppIdentityDbContext> Database() =>
        new DbContextOptionsBuilder<AppIdentityDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;

    private static async Task SeedCustomer(DbContextOptions<AppIdentityDbContext> options)
    {
        await using var context = new AppIdentityDbContext(options);
        context.BillingClaims.Add(new BillingClaim
        {
            Id = "customer:user-1", UserId = "user-1", Kind = "Customer", Reference = "customer-ref",
            State = "Completed", ProviderId = CustomerId, CreatedAt = DateTimeOffset.UtcNow
        });
        await context.SaveChangesAsync();
    }

    // Use the app's SDK registration, including its write guard and retry settings; only
    // the named client's primary transport is replaced, so no network traffic leaves the test.
    private sealed class BillingHarness : IDisposable
    {
        private readonly ServiceProvider _services;
        public MaxioGateway Gateway { get; }

        public BillingHarness(ProviderStub provider, string? baseUrl = null)
        {
            var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Maxio:ApiKey"] = "test-api-key",
                ["Maxio:Subdomain"] = "test",
                ["Maxio:ProductFamilyHandle"] = "family",
                ["Maxio:BaseUrl"] = baseUrl
            }).Build();
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddSubscriptionBilling(configuration, new TestEnvironment());
            services.AddHttpClient("MaxioSubscriptionBilling").ConfigurePrimaryHttpMessageHandler(() => provider);
            _services = services.BuildServiceProvider();
            // The gateway is scoped in production; it only depends on the singleton SDK and settings.
            var client = _services.GetRequiredService<MaxioAdvancedBilling.MaxioAdvancedBillingClient>();
            Gateway = new MaxioGateway(client, _services.GetRequiredService<MaxioSettings>());
        }

        public void Dispose() => _services.Dispose();
    }

    private sealed class TestEnvironment : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = Environments.Development;
        public string ApplicationName { get; set; } = "SubscriptionIntegrationTests";
        public string ContentRootPath { get; set; } = ".";
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }

    private static SubscriptionService Service(AppIdentityDbContext context, MaxioGateway gateway) =>
        new(new BillingClaimStore(context), gateway, NullLogger<SubscriptionService>.Instance);

    private sealed record CapturedRequest(HttpMethod Method, string Path, string Query, string? Body, string Authority);

    private sealed class ProviderStub : HttpMessageHandler
    {
        public readonly ConcurrentQueue<CapturedRequest> Requests = new();
        public readonly TaskCompletionSource<bool> PostEntered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource<bool> ReleasePost = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public string? FailPost { get; init; }
        public string? BlockPost { get; init; }
        public string? LookupFound { get; set; }
        public bool WrongCustomer { get; set; }
        public bool WrongPlan { get; set; }
        public bool FullPlanPages { get; init; }
        public string? ResponseCollectionMethod { get; init; }

        public int PostCount(string kind) => Requests.Count(r => r.Method == HttpMethod.Post && r.Path == PostPath(kind));
        public string PostBody(string kind) => Requests.Single(r => r.Method == HttpMethod.Post && r.Path == PostPath(kind)).Body!;
        public string? PostReference(string kind)
        {
            using var json = JsonDocument.Parse(PostBody(kind));
            return json.RootElement.GetProperty(kind.ToLowerInvariant()).GetProperty("reference").GetString();
        }
        public bool SawLookup(string kind, string reference) => Requests.Any(r => r.Method == HttpMethod.Get &&
            r.Path == LookupPath(kind) && QueryHelpers.ParseQuery(r.Query)["reference"] == reference);
        private static string PostPath(string kind) => kind == "Customer" ? "/customers.json" : "/subscriptions.json";
        private static string LookupPath(string kind) => kind == "Customer" ? "/customers/lookup.json" : "/subscriptions/lookup.json";

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var uri = request.RequestUri!;
            var body = request.Content == null ? null : await request.Content.ReadAsStringAsync(ct);
            Requests.Enqueue(new CapturedRequest(request.Method, uri.AbsolutePath, uri.Query, body, uri.GetLeftPart(UriPartial.Authority)));
            if (request.Method == HttpMethod.Get && uri.AbsolutePath.Contains("/product_families/", StringComparison.Ordinal))
            {
                var plan = new { product = new { handle = Plan, name = "Plan", price_in_cents = 1000, interval = 1, interval_unit = "month" } };
                return Json(HttpStatusCode.OK, Enumerable.Repeat(plan, FullPlanPages ? 200 : 1).ToArray());
            }

            var kind = uri.AbsolutePath.StartsWith("/customers", StringComparison.Ordinal) ? "Customer" : "Subscription";
            if (request.Method == HttpMethod.Get && uri.AbsolutePath == LookupPath(kind))
            {
                if (LookupFound != kind) return Json(HttpStatusCode.NotFound, new { error = "not found" });
                var reference = QueryHelpers.ParseQuery(uri.Query)["reference"].ToString();
                return kind == "Customer" ? Customer(reference) : Subscription(reference);
            }
            if (request.Method == HttpMethod.Post && uri.AbsolutePath == PostPath(kind))
            {
                using var json = JsonDocument.Parse(body!);
                var reference = json.RootElement.GetProperty(kind.ToLowerInvariant()).GetProperty("reference").GetString()!;
                if (BlockPost == kind)
                {
                    PostEntered.TrySetResult(true);
                    await ReleasePost.Task.WaitAsync(ct);
                }
                if (FailPost == kind) throw new HttpRequestException("simulated connection loss after dispatch");
                return kind == "Customer" ? Customer(reference) : Subscription(reference);
            }
            throw new InvalidOperationException($"Unexpected provider request: {request.Method} {uri}");
        }

        private static HttpResponseMessage Customer(string reference) => Json(HttpStatusCode.OK, new { customer = new { id = CustomerId, reference } });
        private HttpResponseMessage Subscription(string reference) => Json(HttpStatusCode.OK, new
        {
            subscription = new { id = SubscriptionId, reference, payment_collection_method = ResponseCollectionMethod, customer = new { id = WrongCustomer ? CustomerId + 1 : CustomerId }, product = new { handle = WrongPlan ? "other-plan" : Plan } }
        });
        private static HttpResponseMessage Json(HttpStatusCode status, object value) => new(status)
        {
            Content = new StringContent(JsonSerializer.Serialize(value), Encoding.UTF8, "application/json")
        };
    }
}
