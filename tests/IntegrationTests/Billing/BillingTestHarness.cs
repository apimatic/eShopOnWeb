#nullable enable
using System;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Configuration;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.eShopWeb.ApplicationCore.Billing;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Services;
using Microsoft.eShopWeb.Infrastructure.Billing;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.Tests.Billing;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace Microsoft.eShopWeb.IntegrationTests.Billing;

/// <summary>
/// Wires the real <see cref="SubscriptionService"/>, <see cref="MaxioBillingGateway"/> (over the real Maxio SDK
/// client) and <see cref="EfSubscriptionClaimStore"/> (EF in-memory) to a <see cref="FakeMaxioServer"/>.
/// </summary>
public sealed class BillingTestHarness
{
    public const string FamilyHandle = "test-family";

    private readonly InMemoryDatabaseRoot _dbRoot = new();
    private readonly string _dbName = "Billing-" + Guid.NewGuid();

    public BillingTestHarness(Action<MaxioOptions>? configure = null)
    {
        Options = new MaxioOptions
        {
            ApiKey = "test-api-key",
            Subdomain = "test-site",
            ProductFamilyHandle = FamilyHandle,
            BaseUrl = "https://maxio.test",
        };
        configure?.Invoke(Options);

        var clientOptions = new MaxioAdvancedBillingClientOptions();
        SubscriptionBillingServiceCollectionExtensions.ConfigureClient(clientOptions, Options);
        clientOptions.Retry = new RetryOptions { Delay = TimeSpan.FromMilliseconds(1), MaxJitter = TimeSpan.Zero };
        clientOptions.Logging = clientOptions.Logging with { LoggerFactory = NullLoggerFactory.Instance };

        Client = new MaxioAdvancedBillingClient(new HttpClient(Maxio) { Timeout = Timeout.InfiniteTimeSpan }, clientOptions);
        Gateway = new MaxioBillingGateway(Client, Microsoft.Extensions.Options.Options.Create(Options), NullLogger<MaxioBillingGateway>.Instance);
    }

    public FakeMaxioServer Maxio { get; } = new();
    public MaxioOptions Options { get; }
    public MaxioAdvancedBillingClient Client { get; }
    public MaxioBillingGateway Gateway { get; }
    public SubscriptionBillingSettings Settings { get; } = new();
    public FakeTimeProvider Clock { get; } = new(new DateTimeOffset(2026, 12, 12, 0, 0, 0, TimeSpan.Zero));

    public CatalogContext NewContext() =>
        new(new DbContextOptionsBuilder<CatalogContext>().UseInMemoryDatabase(_dbName, _dbRoot).Options);

    /// <summary>A service with its own DbContext — like one HTTP request scope.</summary>
    public SubscriptionService NewService(CatalogContext? context = null)
    {
        var directory = Substitute.For<ISubscriberDirectory>();
        directory.FindByUserNameAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(ci => Task.FromResult<Subscriber?>(new Subscriber(ci.Arg<string>(), ci.Arg<string>())));

        return new SubscriptionService(
            Gateway,
            new EfSubscriptionClaimStore(context ?? NewContext()),
            directory,
            Settings,
            Clock,
            Substitute.For<IAppLogger<SubscriptionService>>());
    }
}

/// <summary>Minimal controllable clock.</summary>
public sealed class FakeTimeProvider : TimeProvider
{
    private DateTimeOffset _now;
    public FakeTimeProvider(DateTimeOffset now) => _now = now;
    public override DateTimeOffset GetUtcNow() => _now;
    public void Advance(TimeSpan by) => _now += by;
}
