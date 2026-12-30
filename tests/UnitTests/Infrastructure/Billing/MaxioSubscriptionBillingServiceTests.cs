using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using Microsoft.eShopWeb.ApplicationCore.Billing;
using Microsoft.eShopWeb.Infrastructure.Billing.Maxio;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace Microsoft.eShopWeb.UnitTests.Infrastructure.Billing;

public class MaxioSubscriptionBillingServiceTests
{
    private const string UserName = "DemoUser@Microsoft.com";
    private const string Reference = "demouser@microsoft.com";
    private const int CustomerId = 7;
    private const int SubscriptionId = 10;

    private const string PlansJson = """
        [
          { "product": { "id": 1, "handle": "eshop-pro", "name": "Pro Plan", "price_in_cents": 29900, "interval": 1, "interval_unit": "month" } },
          { "product": { "id": 2, "handle": "basic-plan", "name": "Basic Plan", "price_in_cents": 2900, "interval": 1, "interval_unit": "month" } },
          { "product": { "id": 3, "handle": "old-plan", "name": "Old", "price_in_cents": 100, "archived_at": "2024-01-01T00:00:00Z" } }
        ]
        """;

    private const string CustomerJson = """{ "customer": { "id": 7, "reference": "demouser@microsoft.com", "email": "demouser@microsoft.com" } }""";
    private const string SiteJson = """{ "site": { "id": 1, "relationship_invoicing_enabled": true } }""";

    private static readonly BillingCustomerIdentity Caller = new(UserName);

    private static string SubscriptionJson(int id, string state, string handle) => $$"""
        { "subscription": { "id": {{id}}, "state": "{{state}}", "product_price_in_cents": 29900, "currency": "USD",
          "next_assessment_at": "2027-01-30T12:00:00+00:00",
          "product": { "id": 1, "handle": "{{handle}}", "name": "Plan {{handle}}", "price_in_cents": 29900, "interval": 1, "interval_unit": "month" },
          "customer": { "id": 7, "reference": "demouser@microsoft.com" } } }
        """;

    private static string ListJson(params string[] subscriptions) => "[" + string.Join(",", subscriptions) + "]";

    [Fact]
    public async Task Subscribe_WhenLiveSubscriptionToPlanExists_ReturnsItWithoutAnyWrite()
    {
        var stub = new MaxioStub(req => Route(req, subscriptions: () => ListJson(SubscriptionJson(SubscriptionId, "active", "eshop-pro"))));
        var service = CreateService(stub);

        var result = await service.SubscribeAsync(Caller, "eshop-pro");

        Assert.True(result.AlreadyInRequestedState);
        Assert.Equal(SubscriptionId, result.Subscription.Id);
        Assert.Equal(0, stub.Count(HttpMethod.Post));
    }

    [Fact]
    public async Task Subscribe_NewShopper_CreatesCustomerAndSubscriptionOnce_BilledByInvoice()
    {
        var stub = new MaxioStub(req => Route(req,
            customerLookup: () => Json(HttpStatusCode.NotFound, ""),
            subscriptions: () => ListJson(),
            createSubscription: () => Json(HttpStatusCode.Created, SubscriptionJson(SubscriptionId, "active", "eshop-pro"))));
        var service = CreateService(stub);

        var result = await service.SubscribeAsync(Caller, "ESHOP-PRO");

        Assert.False(result.AlreadyInRequestedState);
        Assert.True(result.Subscription.IsActive);
        Assert.Equal("eshop-pro", result.Subscription.PlanHandle);
        Assert.Equal(1, stub.Count(HttpMethod.Post, "/customers.json"));
        Assert.Equal(1, stub.Count(HttpMethod.Post, "/subscriptions.json"));

        var customerBody = stub.BodyOf(HttpMethod.Post, "/customers.json");
        Assert.Contains("\"reference\":\"demouser@microsoft.com\"", customerBody);

        var subscriptionBody = stub.BodyOf(HttpMethod.Post, "/subscriptions.json");
        Assert.Contains("\"product_handle\":\"eshop-pro\"", subscriptionBody);
        Assert.Contains("\"customer_id\":7", subscriptionBody);
        Assert.Contains("\"payment_collection_method\":\"remittance\"", subscriptionBody);
    }

    [Fact]
    public async Task Subscribe_StatementBasedSite_UsesInvoiceCollection()
    {
        var stub = new MaxioStub(req => Route(req,
            site: () => Json(HttpStatusCode.OK, """{ "site": { "id": 1, "relationship_invoicing_enabled": false } }"""),
            subscriptions: () => ListJson(),
            createSubscription: () => Json(HttpStatusCode.Created, SubscriptionJson(SubscriptionId, "active", "eshop-pro"))));
        var service = CreateService(stub);

        await service.SubscribeAsync(Caller, "eshop-pro");

        Assert.Contains("\"payment_collection_method\":\"invoice\"", stub.BodyOf(HttpMethod.Post, "/subscriptions.json"));
    }

    [Fact]
    public async Task Subscribe_ConnectionDropsAfterSend_ReconcilesByReadAndNeverResends()
    {
        var listCalls = 0;
        var stub = new MaxioStub(req => Route(req,
            subscriptions: () => ++listCalls == 1 ? ListJson() : ListJson(SubscriptionJson(SubscriptionId, "active", "eshop-pro")),
            createSubscription: () => throw new HttpRequestException("connection reset")));
        var service = CreateService(stub);

        var result = await service.SubscribeAsync(Caller, "eshop-pro");

        Assert.Equal(SubscriptionId, result.Subscription.Id);
        Assert.Equal(1, stub.Count(HttpMethod.Post, "/subscriptions.json"));
    }

    [Fact]
    public async Task Subscribe_ConnectionDropsAndNothingLanded_ReportsOutcomeUnknown()
    {
        var stub = new MaxioStub(req => Route(req,
            subscriptions: () => ListJson(),
            createSubscription: () => throw new HttpRequestException("connection reset")));
        var service = CreateService(stub);

        var ex = await Assert.ThrowsAsync<SubscriptionBillingException>(() => service.SubscribeAsync(Caller, "eshop-pro"));

        Assert.Equal(BillingFailureKind.OutcomeUnknown, ex.Kind);
        Assert.Equal(1, stub.Count(HttpMethod.Post, "/subscriptions.json"));
    }

    [Fact]
    public async Task Subscribe_ProviderRefuses_SurfacesReasonsAndDoesNotResend()
    {
        var stub = new MaxioStub(req => Route(req,
            subscriptions: () => ListJson(),
            createSubscription: () => Json((HttpStatusCode)422, """{ "errors": ["No payment method was on file for the $299.00 balance"] }""")));
        var service = CreateService(stub);

        var ex = await Assert.ThrowsAsync<SubscriptionBillingException>(() => service.SubscribeAsync(Caller, "eshop-pro"));

        Assert.Equal(BillingFailureKind.Rejected, ex.Kind);
        Assert.Contains("No payment method was on file for the $299.00 balance", ex.Details);
        Assert.Equal(1, stub.Count(HttpMethod.Post, "/subscriptions.json"));
    }

    [Fact]
    public async Task Subscribe_PlanNotOffered_IsInvalidRequest_AndNothingIsWritten()
    {
        var stub = new MaxioStub(req => Route(req));
        var service = CreateService(stub);

        var ex = await Assert.ThrowsAsync<SubscriptionBillingException>(() => service.SubscribeAsync(Caller, "old-plan"));

        Assert.Equal(BillingFailureKind.InvalidRequest, ex.Kind);
        Assert.Equal(0, stub.Count(HttpMethod.Post));
    }

    [Fact]
    public async Task GetSubscriptions_ShopperWithoutCustomer_ReturnsEmptyAndCreatesNothing()
    {
        var stub = new MaxioStub(req => Route(req, customerLookup: () => Json(HttpStatusCode.NotFound, "")));
        var service = CreateService(stub);

        var subscriptions = await service.GetSubscriptionsAsync(Caller);

        Assert.Empty(subscriptions);
        Assert.Equal(0, stub.Count(HttpMethod.Post));
    }

    [Fact]
    public async Task Switch_ActiveSubscription_MigratesOnceToTheRequestedPlan()
    {
        var stub = new MaxioStub(req => Route(req,
            subscriptions: () => ListJson(SubscriptionJson(SubscriptionId, "active", "eshop-pro")),
            migrate: () => Json(HttpStatusCode.OK, SubscriptionJson(SubscriptionId, "active", "basic-plan"))));
        var service = CreateService(stub);

        var result = await service.SwitchPlanAsync(Caller, SubscriptionId, "basic-plan");

        Assert.Equal("basic-plan", result.Subscription.PlanHandle);
        Assert.False(result.AlreadyInRequestedState);
        Assert.Equal(1, stub.Count(HttpMethod.Post, $"/subscriptions/{SubscriptionId}/migrations.json"));
        Assert.Contains("\"product_handle\":\"basic-plan\"", stub.BodyOf(HttpMethod.Post, $"/subscriptions/{SubscriptionId}/migrations.json"));
    }

    [Fact]
    public async Task Switch_AlreadyOnPlan_IsAnsweredWithoutWriting()
    {
        var stub = new MaxioStub(req => Route(req, subscriptions: () => ListJson(SubscriptionJson(SubscriptionId, "active", "basic-plan"))));
        var service = CreateService(stub);

        var result = await service.SwitchPlanAsync(Caller, SubscriptionId, "basic-plan");

        Assert.True(result.AlreadyInRequestedState);
        Assert.Equal(0, stub.Count(HttpMethod.Post));
    }

    [Fact]
    public async Task Switch_SubscriptionNotOwnedByCaller_IsNotFound_AndNothingIsWritten()
    {
        var stub = new MaxioStub(req => Route(req, subscriptions: () => ListJson(SubscriptionJson(99, "active", "eshop-pro"))));
        var service = CreateService(stub);

        var ex = await Assert.ThrowsAsync<SubscriptionBillingException>(() => service.SwitchPlanAsync(Caller, SubscriptionId, "basic-plan"));

        Assert.Equal(BillingFailureKind.NotFound, ex.Kind);
        Assert.Equal(0, stub.Count(HttpMethod.Post));
    }

    [Fact]
    public async Task Cancel_AlreadyCanceled_DoesNotSendTheCancellation()
    {
        var stub = new MaxioStub(req => Route(req, subscriptions: () => ListJson(SubscriptionJson(SubscriptionId, "canceled", "eshop-pro"))));
        var service = CreateService(stub);

        var result = await service.CancelAsync(Caller, SubscriptionId);

        Assert.True(result.AlreadyInRequestedState);
        Assert.Equal(0, stub.Count(HttpMethod.Delete));
    }

    [Fact]
    public async Task Cancel_Active_SendsOneCancellation()
    {
        var stub = new MaxioStub(req => Route(req,
            subscriptions: () => ListJson(SubscriptionJson(SubscriptionId, "active", "eshop-pro")),
            cancel: () => Json(HttpStatusCode.OK, SubscriptionJson(SubscriptionId, "canceled", "eshop-pro"))));
        var service = CreateService(stub);

        var result = await service.CancelAsync(Caller, SubscriptionId);

        Assert.Equal("canceled", result.Subscription.State);
        Assert.False(result.Subscription.IsActive);
        Assert.Null(result.Subscription.NextBillingAt);
        Assert.Equal(1, stub.Count(HttpMethod.Delete));
    }

    [Fact]
    public async Task Cancel_ProviderAnswers503_IsNotResent_AndStandsAsUnavailable()
    {
        var stub = new MaxioStub(req => Route(req,
            subscriptions: () => ListJson(SubscriptionJson(SubscriptionId, "active", "eshop-pro")),
            cancel: () => Json(HttpStatusCode.ServiceUnavailable, "")));
        var service = CreateService(stub);

        var ex = await Assert.ThrowsAsync<SubscriptionBillingException>(() => service.CancelAsync(Caller, SubscriptionId));

        Assert.Equal(BillingFailureKind.ProviderUnavailable, ex.Kind);
        Assert.Equal(1, stub.Count(HttpMethod.Delete));
    }

    [Fact]
    public async Task Plans_ListingThatHitsThePageCap_IsFlaggedTruncated()
    {
        var page = "[" + string.Join(",", Enumerable.Range(1, MaxioSubscriptionBillingService.CatalogPageSize)
            .Select(i => $$"""{ "product": { "id": {{i}}, "handle": "plan-{{i}}", "name": "Plan {{i}}", "price_in_cents": 100 } }""")) + "]";
        var stub = new MaxioStub(req => Route(req, plans: () => Json(HttpStatusCode.OK, page)));
        var service = CreateService(stub);

        var catalog = await service.GetPlansAsync();

        Assert.True(catalog.IsTruncated);
        Assert.Equal(MaxioSubscriptionBillingService.CatalogMaxPages, stub.Count(HttpMethod.Get, "/products.json"));
    }

    [Fact]
    public async Task Plans_ExcludeArchivedProducts_AndAreComplete()
    {
        var stub = new MaxioStub(req => Route(req));
        var service = CreateService(stub);

        var catalog = await service.GetPlansAsync();

        Assert.False(catalog.IsTruncated);
        Assert.Equal(new[] { "eshop-pro", "basic-plan" }, catalog.Plans.Select(p => p.Handle));
        Assert.Contains("product_families/handle", stub.Calls.First().Path);
    }

    [Fact]
    public void SettingsValidator_RefusesMissingValues_WithoutEchoingThem()
    {
        var result = new MaxioSettingsValidator().Validate(null, new MaxioSettings { ApiKey = " ", Subdomain = null, ProductFamilyHandle = "" });

        Assert.True(result.Failed);
        Assert.Contains(result.Failures!, f => f.Contains("Maxio:ApiKey"));
        Assert.Contains(result.Failures!, f => f.Contains("Maxio:Subdomain"));
        Assert.Contains(result.Failures!, f => f.Contains("Maxio:ProductFamilyHandle"));
    }

    [Fact]
    public void SettingsValidator_AcceptsBaseUrlInPlaceOfSubdomain()
    {
        var result = new MaxioSettingsValidator().Validate(null, new MaxioSettings { ApiKey = "k", ProductFamilyHandle = "f", BaseUrl = "https://example.test" });

        Assert.True(result.Succeeded);
    }

    // ------------------------------------------------------------------ helpers

    private static MaxioSubscriptionBillingService CreateService(MaxioStub stub)
    {
        var options = new MaxioAdvancedBillingClientOptions
        {
            BasicAuth = new BasicAuthCredentials { Username = "test-key", Password = "x" },
        };
        options.Server.Production.Us.BaseUrl = "https://maxio.test";

        var client = new MaxioAdvancedBillingClient(new HttpClient(stub) { Timeout = Timeout.InfiniteTimeSpan }, options);
        return new MaxioSubscriptionBillingService(
            client,
            new KeyedTurns(),
            new MemoryCache(new MemoryCacheOptions()),
            Options.Create(new MaxioSettings { ProductFamilyHandle = "test-family" }),
            NullLogger<MaxioSubscriptionBillingService>.Instance);
    }

    private static HttpResponseMessage Route(
        HttpRequestMessage request,
        Func<HttpResponseMessage>? plans = null,
        Func<HttpResponseMessage>? customerLookup = null,
        Func<string>? subscriptions = null,
        Func<HttpResponseMessage>? site = null,
        Func<HttpResponseMessage>? createSubscription = null,
        Func<HttpResponseMessage>? migrate = null,
        Func<HttpResponseMessage>? cancel = null)
    {
        var path = request.RequestUri!.AbsolutePath;
        var method = request.Method;

        if (method == HttpMethod.Get && path.EndsWith("/products.json"))
            return plans?.Invoke() ?? Json(HttpStatusCode.OK, PlansJson);
        if (method == HttpMethod.Get && path == "/customers/lookup.json")
            return customerLookup?.Invoke() ?? Json(HttpStatusCode.OK, CustomerJson);
        if (method == HttpMethod.Post && path == "/customers.json")
            return Json(HttpStatusCode.Created, CustomerJson);
        if (method == HttpMethod.Get && path == $"/customers/{CustomerId}/subscriptions.json")
            return Json(HttpStatusCode.OK, subscriptions?.Invoke() ?? ListJson());
        if (method == HttpMethod.Get && path == "/site.json")
            return site?.Invoke() ?? Json(HttpStatusCode.OK, SiteJson);
        if (method == HttpMethod.Post && path == "/subscriptions.json" && createSubscription is not null)
            return createSubscription();
        if (method == HttpMethod.Post && path == $"/subscriptions/{SubscriptionId}/migrations.json" && migrate is not null)
            return migrate();
        if (method == HttpMethod.Delete && path == $"/subscriptions/{SubscriptionId}.json" && cancel is not null)
            return cancel();
        if (method == HttpMethod.Get && path == $"/subscriptions/{SubscriptionId}.json")
            return Json(HttpStatusCode.OK, SubscriptionJson(SubscriptionId, "active", "eshop-pro"));

        throw new InvalidOperationException($"Unexpected Maxio call {method} {path}");
    }

    private static HttpResponseMessage Json(HttpStatusCode status, string json) =>
        new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private sealed class MaxioStub : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _responder;

        public MaxioStub(Func<HttpRequestMessage, HttpResponseMessage> responder) => _responder = responder;

        public List<(HttpMethod Method, string Path, string? Body)> Calls { get; } = new();

        public int Count(HttpMethod method, string? pathSuffix = null) =>
            Calls.Count(c => c.Method == method && (pathSuffix is null || c.Path.EndsWith(pathSuffix)));

        public string BodyOf(HttpMethod method, string path) =>
            Calls.Single(c => c.Method == method && c.Path == path).Body ?? string.Empty;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            // Read the body now: the SDK disposes request content after each attempt.
            var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
            Calls.Add((request.Method, request.RequestUri!.AbsolutePath, body));
            var response = _responder(request);
            response.RequestMessage = request;
            return response;
        }
    }
}
