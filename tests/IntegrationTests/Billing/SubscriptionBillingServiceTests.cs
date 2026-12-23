#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Billing;
using Microsoft.eShopWeb.ApplicationCore.Entities.BillingAggregate;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Billing;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using NSubstitute;
using Xunit;

namespace Microsoft.eShopWeb.IntegrationTests.Billing;

public sealed class SubscriptionBillingServiceTests : IDisposable
{
    private const string User = "shopper@example.com";
    private const string CustomersPath = "/base/customers.json";
    private const string SubscriptionsPath = "/base/subscriptions.json";

    private readonly FakeMaxio _maxio = new();
    private readonly OffsetClock _clock = new();
    private readonly ServiceProvider _services;

    public SubscriptionBillingServiceTests()
    {
        _services = BuildServices(new() { ["Maxio:BaseUrl"] = FakeMaxio.BaseUrl });
    }

    public void Dispose() => _services.Dispose();

    [Fact]
    public async Task ListsOfferedPlansOfTheConfiguredFamily()
    {
        var result = await Run(s => s.ListPlansAsync());

        Assert.False(result.IsTruncated);
        Assert.Equal(["gold", "silver"], result.Plans.Select(p => p.Handle));
        Assert.Equal(new SubscriptionPlan("gold", "Gold", null, 29900, "USD", 1, "month", false), result.Plans[0]);
    }

    [Fact]
    public async Task ListsPlansFromEveryPage()
    {
        _maxio.Products.AddRange(Enumerable.Range(10, 250).Select(i => FakeMaxio.Product(i, $"plan-{i}", $"Plan {i}", i)));

        var result = await Run(s => s.ListPlansAsync());

        Assert.Equal(252, result.Plans.Count);
        Assert.False(result.IsTruncated);
    }

    [Fact]
    public async Task SaysSoWhenThePlanListIsCutShort()
    {
        // A server that ignores "page" and always answers with a full one.
        var fullPage = new JsonArray(Enumerable.Range(1, 200)
            .Select(i => (JsonNode)new JsonObject { ["product"] = FakeMaxio.Product(i, $"plan-{i}", "P", 1) }).ToArray());
        _maxio.Before = r => r.RequestUri!.AbsolutePath.EndsWith("/products.json") ? FakeMaxio.Json(HttpStatusCode.OK, fullPage) : null;

        var result = await Run(s => s.ListPlansAsync());

        Assert.True(result.IsTruncated);
        var ex = await Assert.ThrowsAsync<BillingProviderException>(() => Run(s => s.SubscribeAsync(User, "beyond-the-cap")));
        Assert.Equal(BillingFailure.Unavailable, ex.Failure);
    }

    [Fact]
    public async Task ListsPlansWithoutCurrencyWhenTheSiteCannotBeRead()
    {
        _maxio.Before = r => r.RequestUri!.AbsolutePath.EndsWith("/site.json") ? new HttpResponseMessage(HttpStatusCode.InternalServerError) : null;

        var result = await Run(s => s.ListPlansAsync());

        Assert.Equal(2, result.Plans.Count);
        Assert.All(result.Plans, p => Assert.Null(p.Currency));
    }

    [Fact]
    public async Task SubscribesANewShopper()
    {
        var result = await Run(s => s.SubscribeAsync(User, "gold"));

        Assert.Equal(SubscribeOutcome.Created, result.Outcome);
        Assert.Equal("gold", result.Subscription!.PlanHandle);
        Assert.Equal(29900, result.Subscription.PriceInCents);
        Assert.Equal("active", result.Subscription.State);
        Assert.Equal(DateTimeOffset.Parse("2030-02-01T00:00:00Z"), result.Subscription.NextBillingAt);

        var customer = Assert.Single(_maxio.Customers);
        Assert.Equal(User, (string?)customer["email"]);
        Assert.DoesNotContain("shopper", (string?)customer["reference"]);
        Assert.Equal($"{customer["reference"]}-gold-1", (string?)Assert.Single(_maxio.Subscriptions)["reference"]);
        Assert.All(_maxio.Requests, r => Assert.Equal("Basic " + Convert.ToBase64String(Encoding.ASCII.GetBytes("test-key:x")), r.Authorization));

        Assert.Equal(result.Subscription, Assert.Single(await Run(s => s.ListSubscriptionsAsync(User))));
    }

    [Fact]
    public async Task ConcurrentRequestsCreateOneCustomerAndOneSubscription()
    {
        _maxio.Latency = TimeSpan.FromMilliseconds(50);

        var results = await Task.WhenAll(Enumerable.Range(0, 6).Select(_ => Run(s => s.SubscribeAsync(User, "gold"))));

        Assert.Single(_maxio.Customers);
        Assert.Single(_maxio.Subscriptions);
        Assert.Equal(1, _maxio.Count(HttpMethod.Post, CustomersPath));
        Assert.Equal(1, _maxio.Count(HttpMethod.Post, SubscriptionsPath));
        Assert.Single(results, r => r.Outcome == SubscribeOutcome.Created);
        Assert.All(results, r => Assert.Equal(5000, r.Subscription!.Id));
    }

    [Fact]
    public async Task ConcurrentRequestsForDifferentPlansShareOneCustomer()
    {
        _maxio.Latency = TimeSpan.FromMilliseconds(50);

        await Task.WhenAll(Run(s => s.SubscribeAsync(User, "gold")), Run(s => s.SubscribeAsync(User, "silver")));

        Assert.Single(_maxio.Customers);
        Assert.Equal(1, _maxio.Count(HttpMethod.Post, CustomersPath));
        Assert.Equal(2, _maxio.Subscriptions.Count);
    }

    [Fact]
    public async Task ReusesWhatMaxioHoldsWhenOurOwnRecordsAreGone()
    {
        await Run(s => s.SubscribeAsync(User, "gold"));
        using var restarted = BuildServices(new() { ["Maxio:BaseUrl"] = FakeMaxio.BaseUrl });

        var result = await Run(s => s.SubscribeAsync(User.ToUpperInvariant(), "gold"), restarted);

        Assert.Equal(SubscribeOutcome.AlreadySubscribed, result.Outcome);
        Assert.Single(_maxio.Customers);
        Assert.Single(_maxio.Subscriptions);
    }

    [Theory]
    [InlineData("canceled", true)]
    [InlineData("expired", true)]
    [InlineData("past_due", false)]
    [InlineData("on_hold", false)]
    [InlineData("a_state_added_later", false)]
    public async Task AllowsSubscribingAgainOnlyOnceTheOldSubscriptionEnded(string state, bool allowed)
    {
        await Run(s => s.SubscribeAsync(User, "gold"));
        _maxio.Subscriptions[0]["state"] = state;

        var result = await Run(s => s.SubscribeAsync(User, "gold"));

        Assert.Equal(allowed ? SubscribeOutcome.Created : SubscribeOutcome.AlreadySubscribed, result.Outcome);
        Assert.Equal(allowed ? 2 : 1, _maxio.Subscriptions.Count);
        if (allowed)
        {
            Assert.EndsWith("-gold-2", (string?)_maxio.Subscriptions[1]["reference"]);
            Assert.Null((await Run(s => s.ListSubscriptionsAsync(User))).Single(s => s.IsEnded).NextBillingAt);
        }
    }

    [Theory]
    [InlineData("no-such-plan")]
    [InlineData("retired")]
    [InlineData("GOLD")]
    public async Task RefusesAPlanThatIsNotOfferedBeforeWritingAnything(string planHandle)
    {
        await Assert.ThrowsAsync<SubscriptionPlanNotFoundException>(() => Run(s => s.SubscribeAsync(User, planHandle)));

        Assert.DoesNotContain(_maxio.Requests, r => r.Method == HttpMethod.Post);
        Assert.Empty(await Claims());
    }

    [Fact]
    public async Task ListsNothingForAShopperMaxioDoesNotKnow()
    {
        Assert.Empty(await Run(s => s.ListSubscriptionsAsync("stranger@example.com")));
    }

    [Theory]
    [InlineData(SubscriptionsPath)]
    [InlineData(CustomersPath)]
    public async Task FindsTheRecordWhenTheConnectionDropsAfterACreateTookEffect(string path)
    {
        _maxio.After = r => ThrowOnPost(r, path, new HttpRequestException("connection reset"));

        var result = await Run(s => s.SubscribeAsync(User, "gold"));

        Assert.Equal(SubscribeOutcome.Created, result.Outcome);
        Assert.Equal(1, _maxio.Count(HttpMethod.Post, path));
        Assert.Single(_maxio.Customers);
        Assert.Single(_maxio.Subscriptions);
        Assert.All(await Claims(), c => Assert.Equal(BillingClaimStatus.Completed, c.Status));
    }

    [Fact]
    public async Task ReportsProcessingAndDoesNotSendAgainWhileASubscriptionCreateMayStillLand()
    {
        _maxio.Before = r => ThrowOnPost(r, SubscriptionsPath, new HttpRequestException("connection reset"));
        var first = await Run(s => s.SubscribeAsync(User, "gold"));
        _maxio.Before = null;

        var second = await Run(s => s.SubscribeAsync(User, "gold"));

        Assert.Equal(SubscribeOutcome.Processing, first.Outcome);
        Assert.Equal(SubscribeOutcome.Processing, second.Outcome);
        Assert.Equal(1, _maxio.Count(HttpMethod.Post, SubscriptionsPath));
        var claim = (await Claims()).Single(c => c.Kind == BillingClaimKind.Subscription);
        Assert.Equal(BillingClaimStatus.Unknown, claim.Status);

        // It never landed: the sweep releases the claim, and the shopper can subscribe.
        _clock.Offset = SubscriptionBillingService.SettleWindow;
        await Sweep();
        Assert.DoesNotContain(await Claims(), c => c.Kind == BillingClaimKind.Subscription);
        Assert.Equal(SubscribeOutcome.Created, (await Run(s => s.SubscribeAsync(User, "gold"))).Outcome);
        Assert.Single(_maxio.Subscriptions);
    }

    [Fact]
    public async Task SweepRecordsASubscriptionThatLandedLate()
    {
        HttpRequestMessage? lost = null;
        _maxio.Before = r => { if (r.Method == HttpMethod.Post && r.RequestUri!.AbsolutePath == SubscriptionsPath) lost = r; return ThrowOnPost(r, SubscriptionsPath, new HttpRequestException("reset")); };
        await Run(s => s.SubscribeAsync(User, "gold"));
        _maxio.Before = null;
        Assert.NotNull(lost);
        using var late = new HttpClient(_maxio, disposeHandler: false);
        var body = _maxio.Requests.Single(r => r.Method == HttpMethod.Post && r.Path == SubscriptionsPath).Body;
        await late.PostAsync($"{FakeMaxio.BaseUrl}/subscriptions.json", new StringContent(body));

        await Sweep();

        var claim = (await Claims()).Single(c => c.Kind == BillingClaimKind.Subscription);
        Assert.Equal(BillingClaimStatus.Completed, claim.Status);
        Assert.Equal(5000, claim.ProviderId);
        Assert.Equal(SubscribeOutcome.AlreadySubscribed, (await Run(s => s.SubscribeAsync(User, "gold"))).Outcome);
    }

    [Theory]
    [InlineData(HttpStatusCode.InternalServerError)]
    [InlineData(HttpStatusCode.ServiceUnavailable)]
    [InlineData(HttpStatusCode.OK)]
    public async Task NeverResendsACreateWhoseAnswerIsUnusable(HttpStatusCode status)
    {
        _maxio.Before = r => IsPost(r, SubscriptionsPath) ? FakeMaxio.Json(status, new JsonObject()) : null;

        var result = await Run(s => s.SubscribeAsync(User, "gold"));

        Assert.Equal(SubscribeOutcome.Processing, result.Outcome);
        Assert.Equal(1, _maxio.Count(HttpMethod.Post, SubscriptionsPath));
    }

    [Fact]
    public async Task ReleasesTheClaimWhenNoConnectionCouldBeMade()
    {
        _maxio.Before = r => ThrowOnPost(r, SubscriptionsPath, new HttpRequestException(HttpRequestError.ConnectionError, "refused"));
        var ex = await Assert.ThrowsAsync<BillingProviderException>(() => Run(s => s.SubscribeAsync(User, "gold")));
        _maxio.Before = null;

        Assert.Equal(BillingFailure.Unavailable, ex.Failure);
        await AssertRetrySucceeds();
    }

    [Fact]
    public async Task PassesOnWhyMaxioRefusedAndLetsTheShopperTryAgain()
    {
        _maxio.Before = r => IsPost(r, SubscriptionsPath)
            ? FakeMaxio.Json(HttpStatusCode.UnprocessableEntity, new JsonObject { ["errors"] = new JsonArray("A payment method is required.") })
            : null;
        var ex = await Assert.ThrowsAsync<BillingProviderException>(() => Run(s => s.SubscribeAsync(User, "gold")));
        _maxio.Before = null;

        Assert.Equal(BillingFailure.Rejected, ex.Failure);
        Assert.Equal("A payment method is required.", ex.Message);
        await AssertRetrySucceeds();
    }

    [Fact]
    public async Task BillsByInvoiceOnASiteWithTheLegacyArchitecture()
    {
        _maxio.RelationshipInvoicing = false;

        Assert.Equal(SubscribeOutcome.Created, (await Run(s => s.SubscribeAsync(User, "gold"))).Outcome);
    }

    [Fact]
    public async Task DoesNotSidestepAPlansNeedForAPaymentMethod()
    {
        _maxio.Products[0]["require_credit_card"] = true;

        var ex = await Assert.ThrowsAsync<BillingProviderException>(() => Run(s => s.SubscribeAsync(User, "gold")));

        Assert.Equal(BillingFailure.Rejected, ex.Failure);
        Assert.Empty(_maxio.Subscriptions);
    }

    [Fact]
    public async Task CreatesNothingWhenTheSiteCannotBeReadToChooseTheCollectionMethod()
    {
        _maxio.Before = r => r.RequestUri!.AbsolutePath.EndsWith("/site.json") ? new HttpResponseMessage(HttpStatusCode.InternalServerError) : null;
        var ex = await Assert.ThrowsAsync<BillingProviderException>(() => Run(s => s.SubscribeAsync(User, "gold")));
        _maxio.Before = null;

        Assert.Equal(BillingFailure.Unavailable, ex.Failure);
        Assert.Equal(0, _maxio.Count(HttpMethod.Post, SubscriptionsPath));
        await AssertRetrySucceeds();
    }

    [Fact]
    public async Task ReadsFieldErrorsFromARefusedCustomer()
    {
        _maxio.Before = r => IsPost(r, CustomersPath)
            ? FakeMaxio.Json(HttpStatusCode.UnprocessableEntity, new JsonObject { ["errors"] = new JsonObject { ["email"] = new JsonArray("is invalid") } })
            : null;

        var ex = await Assert.ThrowsAsync<BillingProviderException>(() => Run(s => s.SubscribeAsync(User, "gold")));

        Assert.Equal(BillingFailure.Rejected, ex.Failure);
        Assert.Equal("email: is invalid", ex.Message);
        Assert.Empty(await Claims());
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized, BillingFailure.Misconfigured)]
    [InlineData(HttpStatusCode.NotFound, BillingFailure.Misconfigured)]
    [InlineData(HttpStatusCode.TooManyRequests, BillingFailure.Unavailable)]
    [InlineData(HttpStatusCode.BadGateway, BillingFailure.Unavailable)]
    [InlineData(HttpStatusCode.OK, BillingFailure.Unavailable)]
    public async Task KeepsReadFailuresDistinctAndFreeOfInternals(HttpStatusCode status, BillingFailure expected)
    {
        _maxio.Before = _ => new HttpResponseMessage(status) { Content = new StringContent("<html>secret detail</html>") };

        var ex = await Assert.ThrowsAsync<BillingProviderException>(() => Run(s => s.ListPlansAsync()));

        Assert.Equal(expected, ex.Failure);
        Assert.DoesNotContain("secret", ex.Message);
        Assert.DoesNotContain("maxio", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task FinishesEnrollingWhenTheShopperHangsUpMidway()
    {
        using var hangUp = new CancellationTokenSource();
        _maxio.After = r => { if (IsPost(r, CustomersPath)) hangUp.Cancel(); };

        var result = await Run(s => s.SubscribeAsync(User, "gold", hangUp.Token));

        Assert.Equal(SubscribeOutcome.Created, result.Outcome);
    }

    [Fact]
    public async Task DerivesTheHostFromTheSubdomainWithoutABaseUrl()
    {
        using var services = BuildServices(new() { ["Maxio:Subdomain"] = "acme" });

        await Assert.ThrowsAsync<BillingProviderException>(() => Run(s => s.ListPlansAsync(), services));

        Assert.All(_maxio.Requests, r => Assert.Equal("https://acme.chargify.com", r.Uri.GetLeftPart(UriPartial.Authority)));
    }

    [Theory]
    [InlineData("Maxio:ApiKey", " ")]
    [InlineData("Maxio:ProductFamilyHandle", "")]
    [InlineData("Maxio:BaseUrl", "")]
    [InlineData("Maxio:BaseUrl", "not-a-url")]
    [InlineData("Maxio:BaseUrl", "https://example.com/?a=b")]
    public void RejectsIncompleteSettingsNamingTheKeyOnly(string key, string value)
    {
        using var services = BuildServices(new() { ["Maxio:BaseUrl"] = FakeMaxio.BaseUrl, [key] = value });

        var ex = Assert.Throws<OptionsValidationException>(() => services.GetRequiredService<IOptions<MaxioSettings>>().Value);

        Assert.Contains(key, ex.Message);
        Assert.DoesNotContain("test-key", ex.Message);
    }

    private async Task AssertRetrySucceeds()
    {
        Assert.Equal(SubscribeOutcome.Created, (await Run(s => s.SubscribeAsync(User, "gold"))).Outcome);
        Assert.Single(_maxio.Subscriptions);
    }

    private static bool IsPost(HttpRequestMessage request, string path) =>
        request.Method == HttpMethod.Post && request.RequestUri!.AbsolutePath == path;

    private static HttpResponseMessage? ThrowOnPost(HttpRequestMessage request, string path, Exception exception) =>
        IsPost(request, path) ? throw exception : null;

    private async Task<T> Run<T>(Func<ISubscriptionBillingService, Task<T>> action, ServiceProvider? services = null)
    {
        using var scope = (services ?? _services).CreateScope();
        return await action(scope.ServiceProvider.GetRequiredService<ISubscriptionBillingService>());
    }

    private async Task Sweep()
    {
        using var scope = _services.CreateScope();
        await scope.ServiceProvider.GetRequiredService<SubscriptionBillingService>().SettleAbandonedClaimsAsync(CancellationToken.None);
    }

    private async Task<List<BillingClaim>> Claims()
    {
        using var scope = _services.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<CatalogContext>().BillingClaims.AsNoTracking().ToListAsync();
    }

    private ServiceProvider BuildServices(Dictionary<string, string?> settings)
    {
        settings.TryAdd("Maxio:ApiKey", "test-key");
        settings.TryAdd("Maxio:ProductFamilyHandle", FakeMaxio.FamilyHandle);
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
        var databaseName = Guid.NewGuid().ToString();
        var emails = Substitute.For<IUserEmailLookup>();
        emails.GetEmailAsync(Arg.Any<string>()).Returns(call => call.Arg<string>());

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<TimeProvider>(_clock);
        services.AddDbContext<CatalogContext>(o => o.UseInMemoryDatabase(databaseName));
        services.AddMaxioBilling(configuration);
        services.AddScoped(_ => emails);
        services.AddHttpClient(MaxioAdvancedBilling.ServiceCollectionExtensions.HttpClientName)
            .ConfigurePrimaryHttpMessageHandler(() => _maxio);

        return services.BuildServiceProvider();
    }

    /// <summary>The real clock, movable: delays still elapse on their own.</summary>
    private sealed class OffsetClock : TimeProvider
    {
        public TimeSpan Offset { get; set; }

        public override DateTimeOffset GetUtcNow() => base.GetUtcNow() + Offset;
    }
}
