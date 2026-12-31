#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Billing;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.eShopWeb.Infrastructure.Maxio;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Microsoft.eShopWeb.IntegrationTests.Billing;

/// <summary>
/// One application instance, wired as in production except for the network and the database.
/// Instances that share a database name behave like hosts that share a database.
/// </summary>
internal sealed class BillingHost : IDisposable
{
    public static readonly BillingUser User = new("shopper@example.com", "shopper@example.com");

    private readonly ServiceProvider _services;

    public BillingHost(FakeMaxio maxio, string? database = null, Dictionary<string, string?>? settings = null)
    {
        database ??= Guid.NewGuid().ToString();
        settings ??= new() { ["Maxio:Subdomain"] = "my-site" };
        settings["Maxio:ApiKey"] = "test-key";
        settings["Maxio:ProductFamilyHandle"] = "my-family";

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDbContext<CatalogContext>(o => o.UseInMemoryDatabase(database));
        services.AddSingleton<IBillingClaimStore, BillingClaimStore>();
        services.AddSingleton(new BillingTimings
        {
            ClaimWait = TimeSpan.FromMilliseconds(600),
            ClaimPollInterval = TimeSpan.FromMilliseconds(20),
            SettleBudget = TimeSpan.FromMilliseconds(500)
        });
        services.AddMaxioBilling(new ConfigurationBuilder().AddInMemoryCollection(settings).Build());
        services.AddHttpClient(MaxioAdvancedBilling.ServiceCollectionExtensions.HttpClientName)
            .ConfigurePrimaryHttpMessageHandler(() => maxio);
        _services = services.BuildServiceProvider(validateScopes: true);
    }

    public ISubscriptionBillingService Billing => _services.CreateScope().ServiceProvider.GetRequiredService<ISubscriptionBillingService>();

    public IBillingClaimStore Claims => _services.GetRequiredService<IBillingClaimStore>();

    public List<BillingClaim> StoredClaims()
    {
        using var scope = _services.CreateScope();
        return scope.ServiceProvider.GetRequiredService<CatalogContext>().BillingClaims.AsNoTracking().ToList();
    }

    /// <summary>Makes every claim look abandoned.</summary>
    public void AgeClaims()
    {
        using var scope = _services.CreateScope();
        var context = scope.ServiceProvider.GetRequiredService<CatalogContext>();
        foreach (var claim in context.BillingClaims)
        {
            context.Entry(claim).Property(c => c.ClaimedAt).CurrentValue = DateTimeOffset.UtcNow.AddMinutes(-10);
        }

        context.SaveChanges();
    }

    public void Dispose() => _services.Dispose();
}
