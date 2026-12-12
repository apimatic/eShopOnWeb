using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;
using Microsoft.eShopWeb.Infrastructure.Billing;
using Microsoft.eShopWeb.Infrastructure.Billing.Maxio;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Xunit;

namespace Microsoft.eShopWeb.IntegrationTests.Billing;

/// <summary>
/// Drives the real service, the real SDK client and the real DI registration against <see cref="FakeMaxio"/>
/// (the SDK's HttpClient seam) and the EF InMemory claim store.
/// </summary>
public class MaxioSubscriptionBillingServiceTests
{
    private static readonly SubscriberProfile Demo = new("demouser@microsoft.com", "demouser@microsoft.com", null, null);

    private static ServiceProvider Build(FakeMaxio fake, IDictionary<string, string?>? overrides = null)
    {
        var settings = new Dictionary<string, string?>
        {
            ["Maxio:ApiKey"] = "test-api-key",
            ["Maxio:BaseUrl"] = "https://maxio.test",
            ["Maxio:ProductFamilyHandle"] = "eshop-subscribe",
        };
        foreach (var (key, value) in overrides ?? new Dictionary<string, string?>())
        {
            settings[key] = value;
        }

        var configuration = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
        var services = new ServiceCollection();
        services.AddLogging();
        var databaseName = Guid.NewGuid().ToString();
        services.AddDbContext<CatalogContext>(o => o.UseInMemoryDatabase(databaseName));
        services.AddMaxioSubscriptionBilling(configuration);
        services.AddHttpClient(MaxioAdvancedBilling.ServiceCollectionExtensions.HttpClientName)
            .ConfigurePrimaryHttpMessageHandler(() => fake);
        return services.BuildServiceProvider();
    }

    private static ISubscriptionBillingService Service(ServiceProvider provider) =>
        provider.CreateScope().ServiceProvider.GetRequiredService<ISubscriptionBillingService>();

    private static async Task<BillingClaim?> SubscriptionClaim(ServiceProvider provider, string planHandle)
    {
        var reference = MaxioSubscriptionBillingService.SubscriptionReference(
            MaxioSubscriptionBillingService.CustomerReference(Demo.UserName), planHandle);
        return await provider.GetRequiredService<BillingClaimStore>().FindAsync("subscription:" + reference, default);
    }

    [Fact]
    public async Task ListPlans_ReturnsNonArchivedProductsOfTheFamily()
    {
        var fake = new FakeMaxio();
        fake.Products.Add(FakeMaxio.Product(3, "old-plan", "Old", 100, archived: true));
        using var provider = Build(fake);

        var catalog = await Service(provider).ListPlansAsync();

        Assert.Equal(new[] { "eshop-pro", "basic-plan" }, catalog.Plans.Select(p => p.Handle));
        Assert.Equal(29900, catalog.Plans[0].PriceInCents);
        Assert.False(catalog.Truncated);
        var call = Assert.Single(fake.Calls);
        Assert.Equal("maxio.test", call.Host);                                  // Maxio:BaseUrl used verbatim
        Assert.Contains("handle%3Aeshop-subscribe", call.Path, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("per_page=200", call.Query);
    }

    [Fact]
    public async Task ListPlans_StopsAtPageCap_AndReportsTruncation()
    {
        var fake = new FakeMaxio { ProductsPerPageOverride = MaxioSubscriptionBillingService.PageSize };
        using var provider = Build(fake);

        var catalog = await Service(provider).ListPlansAsync();

        Assert.True(catalog.Truncated);
        Assert.Equal(MaxioSubscriptionBillingService.MaxPages, fake.CountCalls(HttpMethod.Get, "/products.json"));
    }

    [Fact]
    public async Task BaseUrl_IsDerivedFromSubdomain_WhenNoOverride()
    {
        var fake = new FakeMaxio();
        using var provider = Build(fake, new Dictionary<string, string?> { ["Maxio:BaseUrl"] = null, ["Maxio:Subdomain"] = "acme-sandbox" });

        await Service(provider).ListPlansAsync();

        Assert.Equal("acme-sandbox.chargify.com", Assert.Single(fake.Calls).Host);
    }

    [Fact]
    public async Task Subscribe_CreatesCustomerThenSubscription_WithReferencesAndInvoiceCollection()
    {
        var fake = new FakeMaxio();
        using var provider = Build(fake);

        var result = await Service(provider).SubscribeAsync(Demo, "eshop-pro");

        Assert.True(result.Created);
        Assert.Equal("active", result.Subscription.State);
        Assert.Equal("eshop-pro", result.Subscription.PlanHandle);
        Assert.Equal(29900, result.Subscription.PriceInCents);
        Assert.Equal(DateTimeOffset.Parse("2027-01-12T06:54:53+05:00"), result.Subscription.NextBillingAt);
        Assert.Equal("remittance", result.Subscription.PaymentCollectionMethod);

        Assert.Equal(1, fake.CountCalls(HttpMethod.Post, "/customers.json"));
        Assert.Equal(1, fake.CountCalls(HttpMethod.Post, "/subscriptions.json"));
        var customerBody = fake.Calls.Single(c => c.Method == HttpMethod.Post && c.Path.EndsWith("/customers.json")).Body!;
        Assert.Contains("\"reference\":\"eshop-", customerBody);
        Assert.Contains("\"email\":\"demouser@microsoft.com\"", customerBody);
        var subscriptionBody = fake.Calls.Single(c => c.Method == HttpMethod.Post && c.Path.EndsWith("/subscriptions.json")).Body!;
        Assert.Contains("\"product_handle\":\"eshop-pro\"", subscriptionBody);
        Assert.Contains("\"payment_collection_method\":\"remittance\"", subscriptionBody);
        Assert.Contains("\"customer_id\":", subscriptionBody);
        Assert.Equal(BillingClaimState.Completed, (await SubscriptionClaim(provider, "eshop-pro"))!.State);
    }

    [Fact]
    public async Task Subscribe_UsesInvoiceCollection_OnStatementBasedSites()
    {
        var fake = new FakeMaxio { RelationshipInvoicing = false };
        using var provider = Build(fake);

        var result = await Service(provider).SubscribeAsync(Demo, "basic-plan");

        Assert.Equal("invoice", result.Subscription.PaymentCollectionMethod);
    }

    [Fact]
    public async Task Subscribe_Repeated_ReturnsExistingSubscription_WithoutSecondWrite()
    {
        var fake = new FakeMaxio();
        using var provider = Build(fake);

        var first = await Service(provider).SubscribeAsync(Demo, "eshop-pro");
        var second = await Service(provider).SubscribeAsync(Demo, "eshop-pro");

        Assert.False(second.Created);
        Assert.Equal(first.Subscription.Id, second.Subscription.Id);
        Assert.Equal(1, fake.CountCalls(HttpMethod.Post, "/customers.json"));
        Assert.Equal(1, fake.CountCalls(HttpMethod.Post, "/subscriptions.json"));
    }

    [Fact]
    public async Task Subscribe_DoubleClick_SendsExactlyOneCustomerAndOneSubscriptionWrite()
    {
        var fake = new FakeMaxio { SubscriptionCreateDelay = TimeSpan.FromMilliseconds(600) };
        using var provider = Build(fake);

        var results = await Task.WhenAll(
            Service(provider).SubscribeAsync(Demo, "eshop-pro"),
            Service(provider).SubscribeAsync(Demo, "eshop-pro"));

        Assert.Equal(results[0].Subscription.Id, results[1].Subscription.Id);
        Assert.Single(results, r => r.Created);
        Assert.Equal(1, fake.CountCalls(HttpMethod.Post, "/customers.json"));
        Assert.Equal(1, fake.CountCalls(HttpMethod.Post, "/subscriptions.json"));
        Assert.Equal(1, fake.SubscriptionCount);
    }

    [Fact]
    public async Task Subscribe_UnknownPlan_IsRejectedBeforeAnyClaimOrWrite()
    {
        var fake = new FakeMaxio();
        using var provider = Build(fake);

        var ex = await Assert.ThrowsAsync<SubscriptionBillingException>(() => Service(provider).SubscribeAsync(Demo, "no-such-plan"));

        Assert.Equal(SubscriptionBillingFailure.InvalidRequest, ex.Failure);
        Assert.DoesNotContain(fake.Calls, c => c.Method == HttpMethod.Post);
        Assert.DoesNotContain(fake.Calls, c => c.Path.Contains("lookup"));
    }

    [Fact]
    public async Task Subscribe_ConnectionDropsAfterSubscriptionLanded_SettlesByReference()
    {
        var fake = new FakeMaxio { NextSubscriptionCreate = FakeFault.DropAfterLanding };
        using var provider = Build(fake);

        var result = await Service(provider).SubscribeAsync(Demo, "eshop-pro");

        Assert.Equal("active", result.Subscription.State);
        Assert.Equal(1, fake.CountCalls(HttpMethod.Post, "/subscriptions.json"));   // the SDK never resent the POST
        Assert.Equal(1, fake.SubscriptionCount);
        Assert.Equal(BillingClaimState.Completed, (await SubscriptionClaim(provider, "eshop-pro"))!.State);
    }

    [Fact]
    public async Task Subscribe_ConnectionDropsBeforeLanding_RecordsUnknown_AndNextRequestSettles()
    {
        var fake = new FakeMaxio { NextSubscriptionCreate = FakeFault.DropBeforeLanding };
        using var provider = Build(fake);

        var ex = await Assert.ThrowsAsync<SubscriptionBillingException>(() => Service(provider).SubscribeAsync(Demo, "eshop-pro"));
        Assert.Equal(SubscriptionBillingFailure.OutcomeUnknown, ex.Failure);
        Assert.Equal(BillingClaimState.Unknown, (await SubscriptionClaim(provider, "eshop-pro"))!.State);
        Assert.Equal(1, fake.CountCalls(HttpMethod.Post, "/subscriptions.json"));

        var retry = await Service(provider).SubscribeAsync(Demo, "eshop-pro");

        Assert.True(retry.Created);
        Assert.Equal(1, fake.SubscriptionCount);
        Assert.Equal(BillingClaimState.Completed, (await SubscriptionClaim(provider, "eshop-pro"))!.State);
    }

    [Fact]
    public async Task Subscribe_ConnectionDropsAfterCustomerLanded_SettlesCustomerByReference()
    {
        var fake = new FakeMaxio { NextCustomerCreate = FakeFault.DropAfterLanding };
        using var provider = Build(fake);

        var result = await Service(provider).SubscribeAsync(Demo, "eshop-pro");

        Assert.True(result.Created);
        Assert.Equal(1, fake.CountCalls(HttpMethod.Post, "/customers.json"));
        Assert.Equal(1, fake.CustomerCount);
    }

    [Fact]
    public async Task Subscribe_ProviderRejects_SurfacesProviderMessage_AndReleasesClaim()
    {
        var fake = new FakeMaxio { NextSubscriptionCreate = FakeFault.Reject422 };
        using var provider = Build(fake);

        var ex = await Assert.ThrowsAsync<SubscriptionBillingException>(() => Service(provider).SubscribeAsync(Demo, "eshop-pro"));

        Assert.Equal(SubscriptionBillingFailure.Rejected, ex.Failure);
        Assert.Contains("No payment method", ex.Message);
        Assert.Null(await SubscriptionClaim(provider, "eshop-pro"));

        var retry = await Service(provider).SubscribeAsync(Demo, "eshop-pro");   // the claim does not block a retry
        Assert.True(retry.Created);
    }

    [Fact]
    public async Task Subscribe_ProviderUnreachable_IsProviderUnavailable_WithNoLeakedDetail()
    {
        var failing = new FailingHandler();
        using var broken = BuildWithHandler(failing);

        var ex = await Assert.ThrowsAsync<SubscriptionBillingException>(() => Service(broken).ListPlansAsync());

        Assert.Equal(SubscriptionBillingFailure.ProviderUnavailable, ex.Failure);
        Assert.DoesNotContain("maxio.test", ex.Message);
        Assert.True(failing.Attempts > 1);   // GETs are retried by the SDK
    }

    [Fact]
    public async Task ListSubscriptions_WithoutCustomer_ReturnsEmpty_AndAfterSubscribe_ReturnsIt()
    {
        var fake = new FakeMaxio();
        using var provider = Build(fake);

        var before = await Service(provider).ListSubscriptionsAsync(Demo.UserName);
        Assert.Empty(before.Subscriptions);

        var created = await Service(provider).SubscribeAsync(Demo, "eshop-pro");
        var after = await Service(provider).ListSubscriptionsAsync(Demo.UserName);

        var listed = Assert.Single(after.Subscriptions);
        Assert.Equal(created.Subscription.Id, listed.Id);
        Assert.False(after.Truncated);

        var other = await Service(provider).ListSubscriptionsAsync("someone-else@example.com");
        Assert.Empty(other.Subscriptions);
    }

    [Fact]
    public void CustomerReference_IsStable_CaseInsensitive_AndHidesTheEmail()
    {
        var a = MaxioSubscriptionBillingService.CustomerReference("DemoUser@Microsoft.com ");
        var b = MaxioSubscriptionBillingService.CustomerReference("demouser@microsoft.com");

        Assert.Equal(a, b);
        Assert.StartsWith("eshop-", a);
        Assert.DoesNotContain("microsoft", a);
    }

    [Fact]
    public void Settings_AreValidatedAtStartup_NamingTheMissingKeys()
    {
        var validator = new MaxioSettingsValidator();

        var empty = validator.Validate(null, new MaxioSettings());
        Assert.True(empty.Failed);
        Assert.Contains("Maxio:ApiKey", empty.FailureMessage);
        Assert.Contains("Maxio:ProductFamilyHandle", empty.FailureMessage);
        Assert.Contains("Maxio:Subdomain", empty.FailureMessage);

        var withOverride = validator.Validate(null, new MaxioSettings { ApiKey = "k", ProductFamilyHandle = "f", BaseUrl = "https://proxy.example" });
        Assert.True(withOverride.Succeeded);

        var badUrl = validator.Validate(null, new MaxioSettings { ApiKey = "k", ProductFamilyHandle = "f", BaseUrl = "not a url" });
        Assert.True(badUrl.Failed);
    }

    [Fact]
    public void MissingSettings_FailOptionsResolution()
    {
        var configuration = new ConfigurationBuilder().Build();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddMaxioSubscriptionBilling(configuration);
        using var provider = services.BuildServiceProvider();

        Assert.Throws<OptionsValidationException>(() => provider.GetRequiredService<IOptions<MaxioSettings>>().Value);
    }

    private static ServiceProvider BuildWithHandler(HttpMessageHandler handler)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Maxio:ApiKey"] = "test-api-key",
            ["Maxio:BaseUrl"] = "https://maxio.test",
            ["Maxio:ProductFamilyHandle"] = "eshop-subscribe",
        }).Build();
        var services = new ServiceCollection();
        services.AddLogging();
        var databaseName = Guid.NewGuid().ToString();
        services.AddDbContext<CatalogContext>(o => o.UseInMemoryDatabase(databaseName));
        services.AddMaxioSubscriptionBilling(configuration);
        services.AddHttpClient(MaxioAdvancedBilling.ServiceCollectionExtensions.HttpClientName)
            .ConfigurePrimaryHttpMessageHandler(() => handler);
        return services.BuildServiceProvider();
    }

    private sealed class FailingHandler : HttpMessageHandler
    {
        public int Attempts;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, System.Threading.CancellationToken cancellationToken)
        {
            System.Threading.Interlocked.Increment(ref Attempts);
            throw new HttpRequestException("No such host is known. (maxio.test:443)");
        }
    }
}
