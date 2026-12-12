#nullable enable
using System;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Billing;
using Microsoft.eShopWeb.Tests.Billing;
using Xunit;

namespace Microsoft.eShopWeb.IntegrationTests.Billing;

public class MaxioBillingGatewayTests
{
    private const string SubscriptionReference = "eshop-sub:5001:test-family";

    [Fact]
    public async Task ListsPlansOfTheConfiguredFamilyByHandleOnTheOverriddenBaseUrl()
    {
        var h = new BillingTestHarness();

        var catalog = await h.Gateway.GetPlanCatalogAsync(CancellationToken.None);

        Assert.Equal(new[] { "basic-plan", "eshop-pro" }, catalog.Plans.Select(p => p.Handle));
        Assert.Equal(29900, catalog.Plans.Single(p => p.Handle == "eshop-pro").PriceInCents);
        Assert.Equal("month", catalog.Plans[0].IntervalUnit);
        Assert.False(catalog.IsTruncated);

        var (method, pathAndQuery, _) = h.Maxio.Requests.Single();
        Assert.Equal(HttpMethod.Get, method);
        Assert.Contains("/product_families/handle:test-family/products.json", Uri.UnescapeDataString(pathAndQuery));
        Assert.Contains("per_page=200", pathAndQuery);
    }

    [Fact]
    public async Task SendsBasicAuthWithTheApiKeyAndPasswordX()
    {
        var h = new BillingTestHarness();
        HttpRequestMessage? seen = null;
        var spy = new SpyHandler(h.Maxio, r => seen = r);
        var clientOptions = new MaxioAdvancedBilling.MaxioAdvancedBillingClientOptions();
        SubscriptionBillingServiceCollectionExtensions.ConfigureClient(clientOptions, h.Options);
        var client = new MaxioAdvancedBilling.MaxioAdvancedBillingClient(new HttpClient(spy), clientOptions);
        var gateway = new MaxioBillingGateway(client, Microsoft.Extensions.Options.Options.Create(h.Options), Microsoft.Extensions.Logging.Abstractions.NullLogger<MaxioBillingGateway>.Instance);

        await gateway.GetPlanCatalogAsync(CancellationToken.None);

        Assert.Equal("Basic", seen!.Headers.Authorization!.Scheme);
        Assert.Equal("test-api-key:x", Encoding.UTF8.GetString(Convert.FromBase64String(seen.Headers.Authorization.Parameter!)));
        Assert.Equal("maxio.test", seen.RequestUri!.Host);
    }

    [Fact]
    public async Task DerivesTheSiteHostFromTheSubdomainWhenNoBaseUrlIsSet()
    {
        var h = new BillingTestHarness(o => o.BaseUrl = null);
        HttpRequestMessage? seen = null;
        var spy = new SpyHandler(h.Maxio, r => seen = r);
        var clientOptions = new MaxioAdvancedBilling.MaxioAdvancedBillingClientOptions();
        SubscriptionBillingServiceCollectionExtensions.ConfigureClient(clientOptions, h.Options);
        var client = new MaxioAdvancedBilling.MaxioAdvancedBillingClient(new HttpClient(spy), clientOptions);
        var gateway = new MaxioBillingGateway(client, Microsoft.Extensions.Options.Options.Create(h.Options), Microsoft.Extensions.Logging.Abstractions.NullLogger<MaxioBillingGateway>.Instance);

        await gateway.GetPlanCatalogAsync(CancellationToken.None);

        Assert.StartsWith("test-site.", seen!.RequestUri!.Host);
    }

    [Fact]
    public async Task FlagsTheCatalogAsTruncatedWhenThePageCapIsHit()
    {
        var h = new BillingTestHarness(o => o.MaxPlanPages = 1);
        h.Maxio.Products.Clear();
        for (var i = 0; i < MaxioBillingGateway.ProductPageSize + 1; i++)
        {
            h.Maxio.Products.Add(($"plan-{i}", $"Plan {i}", 100, false));
        }

        var catalog = await h.Gateway.GetPlanCatalogAsync(CancellationToken.None);

        Assert.True(catalog.IsTruncated);
        Assert.Equal(MaxioBillingGateway.ProductPageSize, catalog.Plans.Count);
    }

    [Fact]
    public async Task CustomerLookupReturnsNullOnlyFor404()
    {
        var h = new BillingTestHarness();
        Assert.Null(await h.Gateway.FindCustomerByReferenceAsync("eshop:nobody", CancellationToken.None));

        h.Maxio.FailLookups = true;
        await Assert.ThrowsAsync<BillingUnavailableException>(() => h.Gateway.FindCustomerByReferenceAsync("eshop:nobody", CancellationToken.None));
    }

    [Fact]
    public async Task CreateSubscriptionSendsPlanCustomerReferenceAndCollectionMethod()
    {
        var h = new BillingTestHarness();

        var created = await h.Gateway.CreateSubscriptionAsync(5001, "eshop-pro", SubscriptionReference, CancellationToken.None);

        Assert.Equal("active", created.State);
        Assert.Equal("eshop-pro", created.PlanHandle);
        Assert.NotNull(created.NextBillingAt);
        var body = h.Maxio.Requests.Single(r => r.Method == HttpMethod.Post).Body!;
        Assert.Contains("\"product_handle\":\"eshop-pro\"", body);
        Assert.Contains("\"customer_id\":5001", body);
        Assert.Contains($"\"reference\":\"{SubscriptionReference}\"", body);
        Assert.Contains("\"payment_collection_method\":\"remittance\"", body);
    }

    [Theory]
    [InlineData(WriteFault.DropConnectionAfterWrite)]
    [InlineData(WriteFault.ServerErrorAfterWrite)]
    [InlineData(WriteFault.UnreadableSuccessBody)]
    public async Task AmbiguousSubscriptionWriteIsSettledByReReadingTheReference(WriteFault fault)
    {
        var h = new BillingTestHarness();
        h.Maxio.SubscriptionPostFaults.Enqueue(fault);

        var settled = await h.Gateway.CreateSubscriptionAsync(5001, "eshop-pro", SubscriptionReference, CancellationToken.None);

        Assert.Equal(SubscriptionReference, settled.Reference);
        Assert.Equal(1, h.Maxio.Count(HttpMethod.Post, "/subscriptions.json")); // never re-sent
        Assert.Equal(1, h.Maxio.Count(HttpMethod.Get, "/subscriptions/lookup.json"));
    }

    [Fact]
    public async Task AmbiguousSubscriptionWriteThatCannotBeReReadIsReportedAsUnknownNotFailed()
    {
        var h = new BillingTestHarness();
        h.Maxio.SubscriptionPostFaults.Enqueue(WriteFault.DropConnectionAfterWrite);
        h.Maxio.FailLookups = true;

        var ex = await Assert.ThrowsAsync<BillingOutcomeUnknownException>(
            () => h.Gateway.CreateSubscriptionAsync(5001, "eshop-pro", SubscriptionReference, CancellationToken.None));

        Assert.Equal(SubscriptionReference, ex.Reference);
        Assert.Equal(1, h.Maxio.Count(HttpMethod.Post, "/subscriptions.json"));
    }

    [Fact]
    public async Task ServerErrorBeforeTheWriteIsADefiniteFailureOnceTheReReadFindsNothing()
    {
        var h = new BillingTestHarness();
        h.Maxio.SubscriptionPostFaults.Enqueue(WriteFault.ServerErrorBeforeWrite);

        var ex = await Assert.ThrowsAsync<BillingUnavailableException>(
            () => h.Gateway.CreateSubscriptionAsync(5001, "eshop-pro", SubscriptionReference, CancellationToken.None));

        Assert.True(ex.IsTransient);
        Assert.Equal(1, h.Maxio.Count(HttpMethod.Post, "/subscriptions.json"));
    }

    [Fact]
    public async Task RejectedSubscriptionCarriesMaxioMessages()
    {
        var h = new BillingTestHarness();
        h.Maxio.SubscriptionPostFaults.Enqueue(WriteFault.Reject);

        var ex = await Assert.ThrowsAsync<BillingRequestRejectedException>(
            () => h.Gateway.CreateSubscriptionAsync(5001, "eshop-pro", SubscriptionReference, CancellationToken.None));

        Assert.Equal(422, ex.ProviderStatusCode);
        Assert.Contains("No payment method was on file for the $299.00 balance", ex.Errors);
    }

    [Fact]
    public async Task AmbiguousCustomerWriteIsSettledByReference()
    {
        var h = new BillingTestHarness();
        h.Maxio.CustomerPostFaults.Enqueue(WriteFault.DropConnectionAfterWrite);

        var customer = await h.Gateway.CreateCustomerAsync(new NewBillingCustomer("eshop:a@b.c", "a@b.c", "a", "eShopOnWeb"), CancellationToken.None);

        Assert.Equal("eshop:a@b.c", customer.Reference);
        Assert.Equal(1, h.Maxio.Count(HttpMethod.Post, "/customers.json"));
    }

    [Fact]
    public async Task FindSubscriptionReturnsNullWhenMaxioHasNone()
    {
        var h = new BillingTestHarness();
        Assert.Null(await h.Gateway.FindSubscriptionByReferenceAsync("eshop-sub:1:none", 1, CancellationToken.None));
    }

    [Fact]
    public void ValidatorNamesMissingKeysWithoutEchoingValues()
    {
        var failures = MaxioOptionsValidator.Validate(new MaxioOptions { ApiKey = " ", Subdomain = "https://bad.example.com", PaymentCollectionMethod = "cash" }).ToList();

        Assert.Contains(failures, f => f.StartsWith("Maxio:ApiKey is not configured"));
        Assert.Contains(failures, f => f.StartsWith("Maxio:ProductFamilyHandle is not configured"));
        Assert.Contains(failures, f => f.StartsWith("Maxio:Subdomain must be a bare site subdomain"));
        Assert.Contains(failures, f => f.StartsWith("Maxio:PaymentCollectionMethod"));
        Assert.DoesNotContain(failures, f => f.Contains("bad.example.com") || f.Contains("cash"));
        Assert.Empty(MaxioOptionsValidator.Validate(new MaxioOptions { ApiKey = "k", ProductFamilyHandle = "f", BaseUrl = "https://proxy.example.com" }));
    }

    private sealed class SpyHandler : DelegatingHandler
    {
        private readonly Action<HttpRequestMessage> _onRequest;
        public SpyHandler(HttpMessageHandler inner, Action<HttpRequestMessage> onRequest) : base(inner) => _onRequest = onRequest;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            _onRequest(request);
            return base.SendAsync(request, cancellationToken);
        }
    }
}
