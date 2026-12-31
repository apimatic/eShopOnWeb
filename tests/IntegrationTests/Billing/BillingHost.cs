#nullable enable
using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Billing;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Billing;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.Infrastructure.Logging;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Microsoft.eShopWeb.IntegrationTests.Billing;

/// <summary>The production billing registration over a fake Maxio and an empty database, with a clock that can be moved.</summary>
public sealed class BillingHost : IDisposable
{
    public static readonly BillingShopper Shopper = new("shopper@example.com", "shopper@example.com");

    private readonly ServiceProvider _services;

    public BillingHost(FakeMaxio? maxio = null, string baseUrl = "http://maxio.test/")
    {
        Maxio = maxio ?? new FakeMaxio();
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Maxio:ApiKey"] = "test-key",
            ["Maxio:ProductFamilyHandle"] = FakeMaxio.Family,
            ["Maxio:BaseUrl"] = baseUrl
        }).Build();

        var database = Guid.NewGuid().ToString();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddScoped(typeof(IAppLogger<>), typeof(LoggerAdapter<>));
        services.AddDbContext<CatalogContext>(o => o.UseInMemoryDatabase(database));
        services.AddSingleton<TimeProvider>(Clock);
        services.AddSubscriptionBilling(configuration);
        services.AddHttpClient(MaxioAdvancedBilling.ServiceCollectionExtensions.HttpClientName)
            .ConfigurePrimaryHttpMessageHandler(() => Maxio);
        _services = services.BuildServiceProvider();
    }

    public FakeMaxio Maxio { get; }
    public ShiftedClock Clock { get; } = new();

    /// <summary>Runs in a scope of its own, as a request would.</summary>
    public async Task<T> RequestAsync<T>(Func<ISubscriptionService, Task<T>> request)
    {
        await using var scope = _services.CreateAsyncScope();
        return await request(scope.ServiceProvider.GetRequiredService<ISubscriptionService>());
    }

    public Task<SubscribeResult> SubscribeAsync(string plan = "pro", BillingShopper? shopper = null) =>
        RequestAsync(s => s.SubscribeAsync(shopper ?? Shopper, plan));

    public async Task WithClaimsAsync(Func<IBillingClaimStore, Task> action)
    {
        await using var scope = _services.CreateAsyncScope();
        await action(scope.ServiceProvider.GetRequiredService<IBillingClaimStore>());
    }

    public void Dispose() => _services.Dispose();

    public sealed class ShiftedClock : TimeProvider
    {
        public TimeSpan Shift { get; set; }
        public override DateTimeOffset GetUtcNow() => base.GetUtcNow() + Shift;
    }
}
