using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.PublicApi.Billing;
using Microsoft.eShopWeb.PublicApi.Billing.Maxio;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

/// <summary>
/// Drives the real billing service + SDK client (as registered by AddMaxioSubscriptionBilling) against an in-memory
/// Maxio, asserting what goes over the wire: writes sent exactly once, repeats answered by reads, ambiguous
/// outcomes reconciled, ownership enforced.
/// </summary>
[TestClass]
public class MaxioSubscriptionBillingServiceTests
{
    private static readonly BillingCustomer Demo = new("demouser@microsoft.com", "demouser@microsoft.com");
    private const string DemoReference = "eshop:demouser@microsoft.com";

    private static (ISubscriptionBillingService Billing, FakeMaxio Maxio) Create(Action<Dictionary<string, string?>>? tweak = null)
    {
        var maxio = new FakeMaxio();
        var settings = new Dictionary<string, string?>(ProgramTest.TestMaxioSettings);
        tweak?.Invoke(settings);
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddMaxioSubscriptionBilling(configuration);
        services.AddHttpClient(MaxioAdvancedBilling.ServiceCollectionExtensions.HttpClientName)
            .ConfigurePrimaryHttpMessageHandler(() => maxio);

        return (services.BuildServiceProvider().GetRequiredService<ISubscriptionBillingService>(), maxio);
    }

    private static async Task<SubscriptionBillingException> Fails(Func<Task> action)
    {
        try
        {
            await action();
        }
        catch (SubscriptionBillingException ex)
        {
            return ex;
        }
        Assert.Fail("Expected a SubscriptionBillingException.");
        return null!;
    }

    private static bool IsPost(HttpRequestMessage r, string path) =>
        r.Method == HttpMethod.Post && r.RequestUri!.AbsolutePath == path;

    // ------------------------------------------------------------ subscribe

    [TestMethod]
    public async Task SubscribeCreatesCustomerAndSubscriptionOnceAndConfirmsPlan()
    {
        var (billing, maxio) = Create();

        var result = await billing.SubscribeAsync(Demo, "eshop-pro", CancellationToken.None);

        Assert.IsTrue(result.Created);
        Assert.AreEqual("eshop-pro", result.Subscription.PlanHandle);
        Assert.AreEqual(299m, result.Subscription.Price);
        Assert.AreEqual("active", result.Subscription.State);
        Assert.IsTrue(result.Subscription.IsActive);
        Assert.IsNotNull(result.Subscription.NextBillingAt);

        Assert.AreEqual(1, maxio.Count(HttpMethod.Post, "/customers.json"));
        Assert.AreEqual(1, maxio.Count(HttpMethod.Post, "/subscriptions.json"));
        var customerBody = JsonNode.Parse(maxio.Requests.Single(r => r.Path == "/customers.json").Body!)!["customer"]!;
        Assert.AreEqual(DemoReference, customerBody["reference"]!.GetValue<string>());

        var subscriptionBody = JsonNode.Parse(maxio.Requests.Single(r => r.Method == HttpMethod.Post && r.Path == "/subscriptions.json").Body!)!["subscription"]!;
        Assert.AreEqual("eshop-pro", subscriptionBody["product_handle"]!.GetValue<string>());
        Assert.AreEqual(maxio.CustomersByReference[DemoReference]["id"]!.GetValue<int>(), subscriptionBody["customer_id"]!.GetValue<int>());
        Assert.AreEqual("remittance", subscriptionBody["payment_collection_method"]!.GetValue<string>());

        // Maxio:BaseUrl is used verbatim as the API base address.
        Assert.IsTrue(maxio.Requests.All(r => r.Uri.Host == "maxio.test"));
    }

    [TestMethod]
    public async Task SubscribeOnStatementSiteBillsByInvoice()
    {
        var (billing, maxio) = Create();
        maxio.RelationshipInvoicing = false;

        await billing.SubscribeAsync(Demo, "basic-plan", CancellationToken.None);

        var body = JsonNode.Parse(maxio.Requests.Single(r => r.Method == HttpMethod.Post && r.Path == "/subscriptions.json").Body!)!;
        Assert.AreEqual("invoice", body["subscription"]!["payment_collection_method"]!.GetValue<string>());
    }

    [TestMethod]
    public async Task SubscribeRefusesWhenSiteArchitectureIsUnknown()
    {
        var (billing, maxio) = Create();
        maxio.RelationshipInvoicing = null;

        var ex = await Fails(() => billing.SubscribeAsync(Demo, "eshop-pro", CancellationToken.None));

        Assert.AreEqual(BillingFailureKind.ProviderUnavailable, ex.Kind);
        Assert.AreEqual(0, maxio.Count(HttpMethod.Post, "/subscriptions.json"));
    }

    [TestMethod]
    public async Task DoubleClickedSubscribeCreatesOneCustomerAndOneSubscription()
    {
        var (billing, maxio) = Create();

        var results = await Task.WhenAll(
            billing.SubscribeAsync(Demo, "eshop-pro", CancellationToken.None),
            billing.SubscribeAsync(Demo, "eshop-pro", CancellationToken.None));
        var third = await billing.SubscribeAsync(Demo, "eshop-pro", CancellationToken.None);

        Assert.AreEqual(1, results.Count(r => r.Created));
        Assert.AreEqual(1, results.Concat(new[] { third }).Select(r => r.Subscription.Id).Distinct().Count());
        Assert.IsFalse(third.Created);
        Assert.AreEqual(1, maxio.Count(HttpMethod.Post, "/customers.json"));
        Assert.AreEqual(1, maxio.Count(HttpMethod.Post, "/subscriptions.json"));
    }

    [TestMethod]
    public async Task SubscribeAfterCancelCreatesANewLiveSubscription()
    {
        var (billing, maxio) = Create();
        var first = await billing.SubscribeAsync(Demo, "eshop-pro", CancellationToken.None);
        await billing.CancelAsync(Demo, first.Subscription.Id, CancellationToken.None);

        var second = await billing.SubscribeAsync(Demo, "eshop-pro", CancellationToken.None);

        Assert.IsTrue(second.Created);
        Assert.AreNotEqual(first.Subscription.Id, second.Subscription.Id);
        Assert.AreEqual("active", second.Subscription.State);
        Assert.AreEqual(1, maxio.Count(HttpMethod.Post, "/customers.json"));
    }

    [TestMethod]
    public async Task SubscribeRejectsAPlanOutsideTheConfiguredFamilyWithoutWriting()
    {
        var (billing, maxio) = Create();

        var ex = await Fails(() => billing.SubscribeAsync(Demo, "not-offered", CancellationToken.None));

        Assert.AreEqual(BillingFailureKind.InvalidRequest, ex.Kind);
        Assert.AreEqual(400, ex.HttpStatusCode);
        Assert.IsFalse(maxio.Requests.Any(r => r.Method != HttpMethod.Get));
    }

    [TestMethod]
    public async Task SubscribeWhoseConnectionDropsAfterMaxioActedIsSettledByARead()
    {
        var (billing, maxio) = Create();
        maxio.AfterApply = (request, response) =>
            IsPost(request, "/subscriptions.json") ? throw new HttpRequestException("connection reset") : response;

        var result = await billing.SubscribeAsync(Demo, "eshop-pro", CancellationToken.None);

        Assert.IsTrue(result.Created);
        Assert.AreEqual("eshop-pro", result.Subscription.PlanHandle);
        Assert.AreEqual(1, maxio.Count(HttpMethod.Post, "/subscriptions.json")); // never resent
    }

    [TestMethod]
    public async Task SubscribeWhoseOutcomeCannotBeConfirmedReportsUnknownNotSuccess()
    {
        var (billing, maxio) = Create();
        maxio.Intercept = (request, _) =>
            IsPost(request, "/subscriptions.json") ? throw new HttpRequestException("connection reset") : null;

        var ex = await Fails(() => billing.SubscribeAsync(Demo, "eshop-pro", CancellationToken.None));

        Assert.AreEqual(BillingFailureKind.OutcomeUnknown, ex.Kind);
        Assert.AreEqual(503, ex.HttpStatusCode);
        Assert.AreEqual(1, maxio.Count(HttpMethod.Post, "/subscriptions.json"));
    }

    [TestMethod]
    public async Task SubscribeIsNotResentWhenMaxioAnswers503()
    {
        var (billing, maxio) = Create();
        maxio.Intercept = (request, _) =>
            IsPost(request, "/subscriptions.json") ? new HttpResponseMessage(HttpStatusCode.ServiceUnavailable) : null;

        var ex = await Fails(() => billing.SubscribeAsync(Demo, "eshop-pro", CancellationToken.None));

        Assert.AreEqual(BillingFailureKind.ProviderUnavailable, ex.Kind);
        Assert.AreEqual(1, maxio.Count(HttpMethod.Post, "/subscriptions.json"));
    }

    [TestMethod]
    public async Task SubscribeRefusalCarriesMaxiosReasons()
    {
        var (billing, maxio) = Create();
        maxio.Intercept = (request, _) => IsPost(request, "/subscriptions.json")
            ? FakeMaxio.Json((HttpStatusCode)422, new JsonObject { ["errors"] = new JsonArray("No payment method was on file for the $299.00 balance") })
            : null;

        var ex = await Fails(() => billing.SubscribeAsync(Demo, "eshop-pro", CancellationToken.None));

        Assert.AreEqual(BillingFailureKind.Rejected, ex.Kind);
        Assert.AreEqual(422, ex.HttpStatusCode);
        CollectionAssert.Contains(ex.Details.ToList(), "No payment method was on file for the $299.00 balance");
    }

    // ------------------------------------------------------------ my subscriptions

    [TestMethod]
    public async Task MySubscriptionsIsEmptyForAShopperWhoNeverSubscribed()
    {
        var (billing, maxio) = Create();

        var mine = await billing.ListMySubscriptionsAsync(Demo, CancellationToken.None);

        Assert.AreEqual(0, mine.Count);
        Assert.IsFalse(maxio.Requests.Any(r => r.Method != HttpMethod.Get));
    }

    // ------------------------------------------------------------ switch

    [TestMethod]
    public async Task SwitchMovesTheSubscriptionToTheNewPlanOnce()
    {
        var (billing, maxio) = Create();
        var subscription = maxio.AddSubscription(maxio.AddCustomer(DemoReference), "eshop-pro");
        var id = subscription["id"]!.GetValue<int>();

        var switched = await Task.WhenAll(
            billing.SwitchPlanAsync(Demo, id, "basic-plan", CancellationToken.None),
            billing.SwitchPlanAsync(Demo, id, "basic-plan", CancellationToken.None));

        Assert.IsTrue(switched.All(s => s.PlanHandle == "basic-plan" && s.Price == 29m));
        Assert.AreEqual(1, maxio.Count(HttpMethod.Post, "/migrations.json"));
        var migration = JsonNode.Parse(maxio.Requests.Single(r => r.Path.EndsWith("/migrations.json")).Body!)!["migration"]!;
        Assert.AreEqual("basic-plan", migration["product_handle"]!.GetValue<string>());
        Assert.IsTrue(migration["preserve_period"]!.GetValue<bool>());
    }

    [TestMethod]
    public async Task SwitchRejectsAnotherShoppersSubscription()
    {
        var (billing, maxio) = Create();
        maxio.AddCustomer(DemoReference);
        var others = maxio.AddSubscription(maxio.AddCustomer("eshop:someone-else@example.com"), "eshop-pro");

        var ex = await Fails(() => billing.SwitchPlanAsync(Demo, others["id"]!.GetValue<int>(), "basic-plan", CancellationToken.None));

        Assert.AreEqual(BillingFailureKind.NotFound, ex.Kind);
        Assert.AreEqual(0, maxio.Count(HttpMethod.Post, "/migrations.json"));
    }

    [TestMethod]
    public async Task SwitchToAPlanOutsideTheFamilyIsRejected()
    {
        var (billing, maxio) = Create();
        var id = maxio.AddSubscription(maxio.AddCustomer(DemoReference), "eshop-pro")["id"]!.GetValue<int>();

        var ex = await Fails(() => billing.SwitchPlanAsync(Demo, id, "not-offered", CancellationToken.None));

        Assert.AreEqual(BillingFailureKind.InvalidRequest, ex.Kind);
        Assert.AreEqual(0, maxio.Count(HttpMethod.Post, "/migrations.json"));
    }

    [TestMethod]
    public async Task SwitchOfACanceledSubscriptionIsAConflict()
    {
        var (billing, maxio) = Create();
        var id = maxio.AddSubscription(maxio.AddCustomer(DemoReference), "eshop-pro", state: "canceled")["id"]!.GetValue<int>();

        var ex = await Fails(() => billing.SwitchPlanAsync(Demo, id, "basic-plan", CancellationToken.None));

        Assert.AreEqual(BillingFailureKind.Conflict, ex.Kind);
        Assert.AreEqual(0, maxio.Count(HttpMethod.Post, "/migrations.json"));
    }

    // ------------------------------------------------------------ cancel

    [TestMethod]
    public async Task CancelEndsTheSubscriptionAndRepeatsSendNothing()
    {
        var (billing, maxio) = Create();
        var id = maxio.AddSubscription(maxio.AddCustomer(DemoReference), "eshop-pro")["id"]!.GetValue<int>();

        var results = await Task.WhenAll(
            billing.CancelAsync(Demo, id, CancellationToken.None),
            billing.CancelAsync(Demo, id, CancellationToken.None));
        var again = await billing.CancelAsync(Demo, id, CancellationToken.None);

        Assert.IsTrue(results.Concat(new[] { again }).All(s => s.State == "canceled" && !s.IsActive && s.NextBillingAt is null));
        Assert.AreEqual(1, maxio.Requests.Count(r => r.Method == HttpMethod.Delete));
    }

    [TestMethod]
    public async Task CancelIsNotResentWhenMaxioAnswers503()
    {
        var (billing, maxio) = Create();
        var id = maxio.AddSubscription(maxio.AddCustomer(DemoReference), "eshop-pro")["id"]!.GetValue<int>();
        // DELETE is retried by the SDK's default policy; the billing service must turn that off for writes.
        maxio.Intercept = (request, _) => request.Method == HttpMethod.Delete ? new HttpResponseMessage(HttpStatusCode.ServiceUnavailable) : null;

        var ex = await Fails(() => billing.CancelAsync(Demo, id, CancellationToken.None));

        Assert.AreEqual(BillingFailureKind.ProviderUnavailable, ex.Kind);
        Assert.AreEqual(1, maxio.Requests.Count(r => r.Method == HttpMethod.Delete));
    }

    // ------------------------------------------------------------ plan catalog

    [TestMethod]
    public async Task PlanCatalogCutShortByThePageCapSaysSo()
    {
        var (billing, maxio) = Create(s => s["Maxio:MaxPlanPages"] = "1");
        for (var i = 0; i < 200; i++)
            maxio.Plans.Insert(0, ($"Filler {i}", $"filler-{i}", 100));

        var catalog = await billing.ListPlansAsync(CancellationToken.None);
        var ex = await Fails(() => billing.SubscribeAsync(Demo, "eshop-pro", CancellationToken.None)); // on page 2

        Assert.IsTrue(catalog.IsTruncated);
        Assert.AreEqual(200, catalog.Plans.Count);
        Assert.AreEqual(BillingFailureKind.ProviderUnavailable, ex.Kind); // never "not offered" on a partial list
    }

    [TestMethod]
    public async Task PlanCatalogListsTheFamilysPlans()
    {
        var (billing, maxio) = Create();

        var catalog = await billing.ListPlansAsync(CancellationToken.None);

        Assert.IsFalse(catalog.IsTruncated);
        CollectionAssert.AreEquivalent(new[] { "eshop-pro", "basic-plan" }, catalog.Plans.Select(p => p.Handle).ToList());
        Assert.IsTrue(maxio.Requests.All(r => r.Path != "/product_families/handle:test-family/products.json" || r.Uri.Query.Contains("per_page=200")));
        Assert.IsTrue(maxio.Requests.Any(r => r.Path == "/product_families/handle:test-family/products.json"));
    }

    // ------------------------------------------------------------ settings

    [TestMethod]
    public void SettingsValidationNamesEveryMissingKeyWithoutEchoingValues()
    {
        var result = new MaxioSettingsValidator().Validate(null, new MaxioSettings { ApiKey = " ", Subdomain = null, ProductFamilyHandle = "" });

        Assert.IsTrue(result.Failed);
        StringAssert.Contains(result.FailureMessage, "Maxio:ApiKey");
        StringAssert.Contains(result.FailureMessage, "Maxio:Subdomain");
        StringAssert.Contains(result.FailureMessage, "Maxio:ProductFamilyHandle");
    }

    [TestMethod]
    public void SettingsWithABaseUrlOverrideDoNotNeedASubdomain()
    {
        var result = new MaxioSettingsValidator().Validate(null,
            new MaxioSettings { ApiKey = "k", ProductFamilyHandle = "f", BaseUrl = "https://proxy.example.com" });

        Assert.IsTrue(result.Succeeded);
    }

    [TestMethod]
    public void HostRefusesToStartWithoutAnApiKey()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Maxio:Subdomain"] = "s",
            ["Maxio:ProductFamilyHandle"] = "f",
        }).Build();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddMaxioSubscriptionBilling(configuration);

        var ex = Assert.ThrowsException<Microsoft.Extensions.Options.OptionsValidationException>(() =>
            services.BuildServiceProvider().GetRequiredService<MaxioAdvancedBilling.MaxioAdvancedBillingClient>());
        StringAssert.Contains(ex.Message, "Maxio:ApiKey");
    }
}
