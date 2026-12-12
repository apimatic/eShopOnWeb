using System;
using System.Collections.Generic;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Billing;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.MaxioBilling;
using Microsoft.eShopWeb.Tests.Shared;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Microsoft.eShopWeb.IntegrationTests.MaxioBilling;

/// <summary>A settable clock; timers fall through to the system implementation.</summary>
internal sealed class MutableClock : TimeProvider
{
    public DateTimeOffset Now { get; set; } = DateTimeOffset.UtcNow;
    public override DateTimeOffset GetUtcNow() => Now;
    public void Advance(TimeSpan by) => Now += by;
}

/// <summary>
/// Wires the production registration (<see cref="MaxioBillingServiceCollectionExtensions.AddMaxioSubscriptionBilling"/>)
/// against an in-memory store, with the SDK's named HttpClient pointed at <see cref="FakeMaxio"/>.
/// </summary>
internal sealed class BillingHarness : IDisposable
{
    public static readonly BillingCustomer Shopper = new("demouser@microsoft.com", "demouser@microsoft.com");

    private readonly ServiceProvider _provider;

    public BillingHarness(FakeMaxio? maxio = null, IDictionary<string, string?>? settings = null, string? databaseName = null)
    {
        Maxio = maxio ?? new FakeMaxio();
        var values = new Dictionary<string, string?>
        {
            ["Maxio:ApiKey"] = "test-api-key",
            ["Maxio:Subdomain"] = "test-site",
            ["Maxio:ProductFamilyHandle"] = FakeMaxio.FamilyHandle,
        };
        foreach (var (key, value) in settings ?? new Dictionary<string, string?>())
        {
            values[key] = value;
        }

        var configuration = new ConfigurationBuilder().AddInMemoryCollection(values).Build();
        var services = new ServiceCollection();
        services.AddLogging();
        var dbName = databaseName ?? Guid.NewGuid().ToString(); // one store per harness, shared by its scopes
        services.AddDbContext<CatalogContext>(o => o.UseInMemoryDatabase(dbName));
        services.AddSingleton<TimeProvider>(Clock);
        services.AddMaxioSubscriptionBilling(configuration);
        services.AddHttpClient(MaxioAdvancedBilling.ServiceCollectionExtensions.HttpClientName)
            .ConfigurePrimaryHttpMessageHandler(() => Maxio);
        _provider = services.BuildServiceProvider();
    }

    public FakeMaxio Maxio { get; }
    public MutableClock Clock { get; } = new();

    /// <summary>A fresh DI scope, i.e. one HTTP request's worth of services.</summary>
    public (IServiceScope Scope, ISubscriptionBillingService Billing) NewRequest()
    {
        var scope = _provider.CreateScope();
        return (scope, scope.ServiceProvider.GetRequiredService<ISubscriptionBillingService>());
    }

    public T Get<T>() where T : notnull => _provider.GetRequiredService<T>();

    public CatalogContext NewDb() => _provider.CreateScope().ServiceProvider.GetRequiredService<CatalogContext>();

    public void Dispose() => _provider.Dispose();
}
