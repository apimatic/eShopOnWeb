using System.Net;
using System.Text;
using Microsoft.eShopWeb.ApplicationCore.Billing;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Billing.Maxio;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Microsoft.eShopWeb.UnitTests.Infrastructure.Billing;

public class MaxioSubscriptionBillingServiceTests
{
    private static readonly Shopper _shopper = new("Shopper+1@example.com", "shopper@example.com");

    private readonly FakeMaxio _maxio = new FakeMaxio().AddProduct("pro", 29900).AddProduct("basic", 2900);

    private ISubscriptionBillingService CreateService(params (string Key, string? Value)[] overrides)
    {
        var settings = new Dictionary<string, string?>
        {
            ["Maxio:ApiKey"] = "test-key",
            ["Maxio:Subdomain"] = "acme",
            ["Maxio:ProductFamilyHandle"] = "family"
        };
        foreach (var (key, value) in overrides)
        {
            settings[key] = value;
        }

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddMaxioBilling(new ConfigurationBuilder().AddInMemoryCollection(settings).Build());
        services.AddHttpClient(MaxioApiClient.HTTP_CLIENT_NAME).ConfigurePrimaryHttpMessageHandler(() => _maxio);
        return services.BuildServiceProvider().GetRequiredService<ISubscriptionBillingService>();
    }

    [Fact]
    public async Task ListsSubscribablePlansCheapestFirst()
    {
        _maxio.AddProduct("retired", 100, archivedAt: "2026-01-01T00:00:00Z").AddProduct(null, 200).AddProduct("card-only", 500, requireCard: true);

        var plans = await CreateService().ListPlansAsync();

        Assert.Equal(new[] { "card-only", "basic", "pro" }, plans.Select(p => p.Handle));
        Assert.True(plans[0].RequiresPaymentMethod);
        Assert.Equal(new SubscriptionPlan("pro", "pro name", null, 299.00m, "USD", 1, "month", false), plans[2]);
    }

    [Fact]
    public async Task ListsPlansFromAllPages()
    {
        for (var i = 0; i < 250; i++)
        {
            _maxio.AddProduct($"plan-{i}", 1000 + i);
        }

        Assert.Equal(252, (await CreateService().ListPlansAsync()).Count);
    }

    [Theory]
    [InlineData(null, "https://acme.chargify.com/site.json")]
    [InlineData("http://localhost:9999/maxio", "http://localhost:9999/maxio/site.json")]
    [InlineData("http://localhost:9999/", "http://localhost:9999/site.json")]
    public async Task DerivesAddressFromSubdomainUnlessBaseUrlIsSet(string? baseUrl, string expectedSiteUrl)
    {
        await CreateService(("Maxio:BaseUrl", baseUrl)).ListPlansAsync();

        Assert.Contains(_maxio.Requests, r => r.RequestUri!.AbsoluteUri == expectedSiteUrl);
        Assert.All(_maxio.Requests, r => Assert.Equal(
            "Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes("test-key:X")), r.Headers.Authorization!.ToString()));
    }

    [Theory]
    [InlineData("Maxio:ApiKey", null)]
    [InlineData("Maxio:ProductFamilyHandle", " ")]
    [InlineData("Maxio:Subdomain", null)]
    [InlineData("Maxio:Subdomain", "evil.example/x")]
    [InlineData("Maxio:BaseUrl", "not a url")]
    public async Task ReportsUnavailableWithoutCallingMaxioWhenMisconfigured(string key, string? value)
    {
        var exception = await Assert.ThrowsAsync<BillingException>(() => CreateService((key, value)).ListPlansAsync());

        Assert.Equal(BillingError.Unavailable, exception.Error);
        Assert.Empty(_maxio.Requests);
    }

    [Fact]
    public async Task SubscribeCreatesCustomerAndSubscription()
    {
        var result = await CreateService().SubscribeAsync(_shopper, "pro");

        Assert.True(result.Created);
        Assert.Equal("pro", result.Subscription.PlanHandle);
        Assert.Equal(299.00m, result.Subscription.Price);
        Assert.Equal("active", result.Subscription.State);
        Assert.Equal(new DateTimeOffset(2027, 1, 31, 10, 50, 56, TimeSpan.Zero), result.Subscription.NextBillingDate);
        Assert.Equal("shopper@example.com", (string?)Assert.Single(_maxio.Customers)["email"]);
        Assert.Equal((long)_maxio.Customers[0]["id"]!, (long)Assert.Single(_maxio.Subscriptions)["customer_id"]!);
    }

    [Theory]
    [InlineData(true, "remittance")]
    [InlineData(false, "invoice")]
    public async Task BillsByInvoiceUsingTheNameTheSiteUnderstands(bool relationshipInvoicing, string expectedMethod)
    {
        _maxio.RelationshipInvoicing = relationshipInvoicing;

        await CreateService().SubscribeAsync(_shopper, "pro");

        Assert.Equal(expectedMethod, _maxio.LastCollectionMethod);
    }

    [Fact]
    public async Task RepeatedSubscribeReturnsExistingSubscriptionRegardlessOfUserNameCase()
    {
        var first = await CreateService().SubscribeAsync(_shopper, "pro");
        var second = await CreateService().SubscribeAsync(_shopper with { UserName = "SHOPPER+1@EXAMPLE.COM" }, "PRO");

        Assert.False(second.Created);
        Assert.Equal(first.Subscription, second.Subscription);
        Assert.Single(_maxio.Customers);
        Assert.Single(_maxio.Subscriptions);
    }

    [Theory]
    [InlineData(1)] // double-clicks on one server
    [InlineData(5)] // requests spread over several servers, which share no locks
    public async Task ConcurrentSubscribesCreateOneCustomerAndOneSubscription(int instances)
    {
        var services = Enumerable.Range(0, instances).Select(_ => CreateService()).ToList();

        var results = await Task.WhenAll(Enumerable.Range(0, 10)
            .Select(i => Task.Run(() => services[i % instances].SubscribeAsync(_shopper, "pro"))));

        Assert.Single(_maxio.Customers);
        Assert.Single(_maxio.Subscriptions);
        Assert.Single(results.Select(r => r.Subscription.Id).Distinct());
        Assert.Single(results, r => r.Created);
    }

    [Fact]
    public async Task SubscribeRecoversWhenMaxioAppliedTheRequestButTheResponseWasLost()
    {
        _maxio.After = r => r.Method == HttpMethod.Post ? FakeMaxio.Respond(HttpStatusCode.BadGateway) : null;

        var result = await CreateService().SubscribeAsync(_shopper, "pro");

        Assert.True(result.Created);
        Assert.Single(_maxio.Customers);
        Assert.Single(_maxio.Subscriptions);
        Assert.Equal(1, _maxio.CountCalls(HttpMethod.Post, "/subscriptions.json"));
    }

    [Fact]
    public async Task ReturningSubscriberGetsANewSubscription()
    {
        var service = CreateService();
        var first = await service.SubscribeAsync(_shopper, "pro");
        _maxio.Subscriptions[0]["state"] = "canceled";

        var second = await service.SubscribeAsync(_shopper, "pro");

        Assert.True(second.Created);
        Assert.NotEqual(first.Subscription.Id, second.Subscription.Id);
        var subscriptions = await service.ListSubscriptionsAsync(_shopper);
        Assert.Equal(new[] { second.Subscription.Id, first.Subscription.Id }, subscriptions.Select(s => s.Id));
        Assert.Null(subscriptions[1].NextBillingDate);
    }

    [Theory]
    [InlineData("past_due")]
    [InlineData("on_hold")]
    [InlineData("unpaid")]
    public async Task SubscriptionInTroubleIsNotDuplicated(string state)
    {
        var service = CreateService();
        await service.SubscribeAsync(_shopper, "pro");
        _maxio.Subscriptions[0]["state"] = state;

        var result = await service.SubscribeAsync(_shopper, "pro");

        Assert.False(result.Created);
        Assert.Equal(state, result.Subscription.State);
    }

    [Fact]
    public async Task ShoppersAreKeptApartAndMayHoldSeveralPlans()
    {
        var service = CreateService();
        await service.SubscribeAsync(_shopper, "pro");
        await service.SubscribeAsync(_shopper, "basic");
        await service.SubscribeAsync(new Shopper("other@example.com", "other@example.com"), "pro");

        Assert.Equal(2, _maxio.Customers.Count);
        Assert.Equal(2, (await service.ListSubscriptionsAsync(_shopper)).Count);
    }

    [Theory]
    [InlineData("missing", BillingError.PlanNotFound)]
    [InlineData("card-only", BillingError.PaymentMethodRequired)]
    public async Task RefusedPlanLeavesNothingBehindInMaxio(string plan, BillingError expected)
    {
        _maxio.AddProduct("card-only", 500, requireCard: true);

        var exception = await Assert.ThrowsAsync<BillingException>(() => CreateService().SubscribeAsync(_shopper, plan));

        Assert.Equal(expected, exception.Error);
        Assert.Empty(_maxio.Customers);
    }

    [Fact]
    public async Task ListingSubscriptionsOfUnknownShopperIsEmptyAndCreatesNothing()
    {
        Assert.Empty(await CreateService().ListSubscriptionsAsync(_shopper));
        Assert.Empty(_maxio.Customers);
    }

    [Fact]
    public async Task RetriesReadsAfterTransientFailure()
    {
        var failures = 1;
        _maxio.Before = _ => failures-- > 0 ? FakeMaxio.Respond(HttpStatusCode.ServiceUnavailable) : null;

        Assert.Equal(2, (await CreateService().ListPlansAsync()).Count);
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized, BillingError.Unavailable)]
    [InlineData(HttpStatusCode.TooManyRequests, BillingError.Unavailable)]
    [InlineData(HttpStatusCode.UnprocessableEntity, BillingError.Rejected)]
    public async Task DoesNotRetryOrLeakDetailsOfDefinitiveFailures(HttpStatusCode status, BillingError expected)
    {
        _maxio.Before = _ => FakeMaxio.Respond(status, """{"errors":["internal detail"]}""");

        var exception = await Assert.ThrowsAsync<BillingException>(() => CreateService().ListPlansAsync());

        Assert.Equal(expected, exception.Error);
        Assert.DoesNotContain("internal detail", exception.Message);
        Assert.Single(_maxio.Requests);
    }
}
