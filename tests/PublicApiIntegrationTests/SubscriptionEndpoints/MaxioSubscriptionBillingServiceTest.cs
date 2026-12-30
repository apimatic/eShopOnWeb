using System;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using Microsoft.eShopWeb.PublicApi.Billing;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

[TestClass]
public class MaxioSubscriptionBillingServiceTest
{
    private static readonly Subscriber Demo = new("eshop:demouser@microsoft.com", "demouser@microsoft.com", "Demouser", "Customer");

    private static (MaxioSubscriptionBillingService Service, FakeMaxio Maxio) Create(Action<FakeMaxio>? arrange = null)
    {
        var maxio = new FakeMaxio();
        arrange?.Invoke(maxio);

        var settings = new MaxioSettings
        {
            ApiKey = "test-key",
            BaseUrl = "https://fake-maxio.test",
            ProductFamilyHandle = "eshop-subscribe",
            MaxRetries = 0,
        };
        var options = new MaxioAdvancedBillingClientOptions();
        BillingServiceCollectionExtensions.ConfigureClient(options, settings);
        options.Logging = options.Logging with { LoggerFactory = NullLoggerFactory.Instance };
        var client = new MaxioAdvancedBillingClient(new HttpClient(maxio), options);

        var service = new MaxioSubscriptionBillingService(client, Options.Create(settings), new Converge(),
            new MemoryCache(new MemoryCacheOptions()), NullLogger<MaxioSubscriptionBillingService>.Instance);
        return (service, maxio);
    }

    [TestMethod]
    public async Task ListsPlansOfConfiguredFamily()
    {
        var (service, maxio) = Create();

        var catalog = await service.ListPlansAsync(CancellationToken.None);

        Assert.IsFalse(catalog.Truncated);
        CollectionAssert.AreEquivalent(new[] { "eshop-pro", "basic-plan" }, catalog.Plans.Select(p => p.Handle).ToArray());
        Assert.AreEqual(29900, catalog.Plans.Single(p => p.Handle == "eshop-pro").PriceInCents);
        Assert.AreEqual("GET /product_families/handle:eshop-subscribe/products.json", maxio.Requests[0]);
    }

    [TestMethod]
    public async Task SubscribeCreatesCustomerAndInvoiceCollectedSubscription()
    {
        var (service, maxio) = Create();

        var subscription = await service.SubscribeAsync(Demo, "eshop-pro", CancellationToken.None);

        Assert.AreEqual("active", subscription.State);
        Assert.AreEqual("eshop-pro", subscription.PlanHandle);
        Assert.AreEqual(29900, subscription.PriceInCents);
        Assert.IsNotNull(subscription.NextBillingAt);
        Assert.AreEqual(1, maxio.Count("POST /customers.json"));
        Assert.AreEqual(1, maxio.Count("POST /subscriptions.json"));
        Assert.AreEqual(Demo.CustomerReference, maxio.Customers.Single().Key);
        Assert.AreEqual("remittance", maxio.Subscriptions.Values.Single().CollectionMethod);
    }

    [TestMethod]
    public async Task SubscribeUsesInvoiceCollectionOnStatementSites()
    {
        var (service, maxio) = Create(m => m.RelationshipInvoicing = false);

        await service.SubscribeAsync(Demo, "basic-plan", CancellationToken.None);

        Assert.AreEqual("invoice", maxio.Subscriptions.Values.Single().CollectionMethod);
    }

    [TestMethod]
    public async Task ConcurrentSubscribesCreateOneCustomerAndOneSubscription()
    {
        var (service, maxio) = Create(m => m.WriteDelay = TimeSpan.FromMilliseconds(200));

        var results = await Task.WhenAll(Enumerable.Range(0, 5)
            .Select(_ => service.SubscribeAsync(Demo, "eshop-pro", CancellationToken.None)));

        Assert.AreEqual(1, results.Select(r => r.Id).Distinct().Count());
        Assert.AreEqual(1, maxio.Count("POST /customers.json"));
        Assert.AreEqual(1, maxio.Count("POST /subscriptions.json"));
    }

    [TestMethod]
    public async Task RepeatSubscribeReturnsExistingSubscriptionWithoutWriting()
    {
        var (service, maxio) = Create();
        var first = await service.SubscribeAsync(Demo, "eshop-pro", CancellationToken.None);

        var second = await service.SubscribeAsync(Demo, "eshop-pro", CancellationToken.None);

        Assert.AreEqual(first.Id, second.Id);
        Assert.AreEqual(1, maxio.Count("POST /subscriptions.json"));
    }

    [TestMethod]
    public async Task DroppedConnectionAfterProviderActedIsReportedAsSuccess()
    {
        var (service, maxio) = Create(m => m.DropConnectionAfterNextSubscriptionCreate = true);

        var subscription = await service.SubscribeAsync(Demo, "eshop-pro", CancellationToken.None);

        Assert.AreEqual("eshop-pro", subscription.PlanHandle);
        Assert.AreEqual(1, maxio.Count("POST /subscriptions.json"), "a POST must never be resent");
        Assert.AreEqual(1, maxio.Subscriptions.Count);
    }

    [TestMethod]
    public async Task UnknownPlanIsRejectedWithoutWriting()
    {
        var (service, maxio) = Create();

        var ex = await Assert.ThrowsExceptionAsync<SubscriptionBillingException>(
            () => service.SubscribeAsync(Demo, "no-such-plan", CancellationToken.None));

        Assert.AreEqual(BillingFailureKind.InvalidRequest, ex.Kind);
        Assert.AreEqual(0, maxio.Count("POST "));
    }

    [TestMethod]
    public async Task ProviderRefusalSurfacesProviderMessage()
    {
        var (service, _) = Create(m => m.RejectSubscriptionCreateWith = "No payment method was on file for the $299.00 balance");

        var ex = await Assert.ThrowsExceptionAsync<SubscriptionBillingException>(
            () => service.SubscribeAsync(Demo, "eshop-pro", CancellationToken.None));

        Assert.AreEqual(BillingFailureKind.Rejected, ex.Kind);
        Assert.AreEqual(422, ex.HttpStatusCode);
        StringAssert.Contains(ex.Message, "No payment method was on file");
    }

    [TestMethod]
    public async Task SwitchMovesSubscriptionToNewPlanImmediately()
    {
        var (service, maxio) = Create();
        var created = await service.SubscribeAsync(Demo, "eshop-pro", CancellationToken.None);

        var switched = await service.SwitchPlanAsync(Demo, created.Id, "basic-plan", CancellationToken.None);

        Assert.AreEqual("basic-plan", switched.PlanHandle);
        Assert.AreEqual("basic-plan", maxio.Subscriptions[created.Id].ProductHandle);
        var putBody = maxio.Bodies[maxio.Requests.FindIndex(r => r.StartsWith("PUT ", StringComparison.Ordinal))]!;
        StringAssert.Contains(putBody, "\"product_change_delayed\":false");
        Assert.IsFalse(putBody.Contains("defer_signup"), "only the product change is sent");

        // Repeating the switch converges without another write.
        await service.SwitchPlanAsync(Demo, created.Id, "basic-plan", CancellationToken.None);
        Assert.AreEqual(1, maxio.Count("PUT "));
    }

    [TestMethod]
    public async Task CancelEndsSubscriptionAndIsIdempotent()
    {
        var (service, maxio) = Create();
        var created = await service.SubscribeAsync(Demo, "eshop-pro", CancellationToken.None);

        var canceled = await service.CancelAsync(Demo, created.Id, CancellationToken.None);
        var again = await service.CancelAsync(Demo, created.Id, CancellationToken.None);

        Assert.AreEqual("canceled", canceled.State);
        Assert.IsFalse(canceled.IsActive);
        Assert.IsNull(canceled.NextBillingAt);
        Assert.AreEqual("canceled", again.State);
        Assert.AreEqual(1, maxio.Count("DELETE "));
    }

    [TestMethod]
    public async Task CannotTouchAnotherShoppersSubscription()
    {
        var (service, maxio) = Create();
        var theirs = await service.SubscribeAsync(Demo, "eshop-pro", CancellationToken.None);
        var intruder = new Subscriber("eshop:intruder@example.com", "intruder@example.com", "In", "Truder");
        await service.SubscribeAsync(intruder, "basic-plan", CancellationToken.None);

        var cancel = await Assert.ThrowsExceptionAsync<SubscriptionBillingException>(
            () => service.CancelAsync(intruder, theirs.Id, CancellationToken.None));
        var switchPlan = await Assert.ThrowsExceptionAsync<SubscriptionBillingException>(
            () => service.SwitchPlanAsync(intruder, theirs.Id, "basic-plan", CancellationToken.None));

        Assert.AreEqual(BillingFailureKind.NotFound, cancel.Kind);
        Assert.AreEqual(BillingFailureKind.NotFound, switchPlan.Kind);
        Assert.AreEqual(0, maxio.Count("DELETE ") + maxio.Count("PUT "));
    }

    [TestMethod]
    public async Task ListingNeverCreatesACustomer()
    {
        var (service, maxio) = Create();

        var list = await service.ListSubscriptionsAsync(Demo, CancellationToken.None);

        Assert.AreEqual(0, list.Subscriptions.Count);
        Assert.AreEqual(0, maxio.Count("POST "));
    }

    [TestMethod]
    public async Task BaseUrlOverrideIsUsedVerbatim()
    {
        var maxio = new FakeMaxio();
        var options = new MaxioAdvancedBillingClientOptions();
        BillingServiceCollectionExtensions.ConfigureClient(options, new MaxioSettings
        {
            ApiKey = "k",
            Subdomain = "ignored-when-base-url-set",
            BaseUrl = "https://proxy.example.test/maxio",
            ProductFamilyHandle = "f",
        });
        options.Logging = options.Logging with { LoggerFactory = NullLoggerFactory.Instance };
        var recorder = new RecordingHandler(maxio);
        var client = new MaxioAdvancedBillingClient(new HttpClient(recorder), options);

        await client.Sites.ReadSite(cancellationToken: CancellationToken.None);

        Assert.AreEqual("https://proxy.example.test/maxio/site.json", recorder.LastUri!.GetLeftPart(UriPartial.Path));
    }

    [TestMethod]
    public async Task SubdomainDerivesSiteBaseUrl()
    {
        var maxio = new FakeMaxio();
        var options = new MaxioAdvancedBillingClientOptions();
        BillingServiceCollectionExtensions.ConfigureClient(options, new MaxioSettings
        {
            ApiKey = "k",
            Subdomain = "my-site",
            ProductFamilyHandle = "f",
        });
        options.Logging = options.Logging with { LoggerFactory = NullLoggerFactory.Instance };
        var recorder = new RecordingHandler(maxio);
        var client = new MaxioAdvancedBillingClient(new HttpClient(recorder), options);

        await client.Sites.ReadSite(cancellationToken: CancellationToken.None);

        Assert.AreEqual("https://my-site.chargify.com/site.json", recorder.LastUri!.GetLeftPart(UriPartial.Path));
        Assert.AreEqual("Basic", recorder.LastAuthorizationScheme);
    }

    private sealed class RecordingHandler : DelegatingHandler
    {
        public RecordingHandler(HttpMessageHandler inner) : base(inner) { }

        public Uri? LastUri { get; private set; }
        public string? LastAuthorizationScheme { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            LastUri = request.RequestUri;
            LastAuthorizationScheme = request.Headers.Authorization?.Scheme;
            return base.SendAsync(request, cancellationToken);
        }
    }
}
