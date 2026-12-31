using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Entities;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Billing;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.Extensions.DependencyInjection;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

/// <summary>The real PublicApi with only Maxio's side of the wire and the clock replaced.</summary>
public sealed class SubscriptionTestHost : IDisposable
{
    private readonly WebApplicationFactory<Program> _baseFactory = new();
    private readonly WebApplicationFactory<Program> _factory;
    private readonly string _databaseName = $"Catalog-{Guid.NewGuid():N}";

    public FakeMaxio Maxio { get; } = new();
    public ShiftableClock Clock { get; } = new();

    public SubscriptionTestHost()
    {
        _factory = _baseFactory.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
        {
            services.AddHttpClient(MaxioAdvancedBilling.ServiceCollectionExtensions.HttpClientName)
                .ConfigurePrimaryHttpMessageHandler(() => Maxio);

            services.AddSingleton<TimeProvider>(Clock);
            services.AddSingleton(new BillingTimings
            {
                SettleBudget = TimeSpan.FromMilliseconds(400),
                SettlePollInterval = TimeSpan.FromMilliseconds(50),
                OwnerPollInterval = TimeSpan.FromMilliseconds(20),
                OwnerWait = TimeSpan.FromSeconds(5)
            });

            // An in-memory database is shared by all hosts in the process that use the same name.
            services.AddScoped(_ => new DbContextOptionsBuilder<CatalogContext>().UseInMemoryDatabase(_databaseName).Options);
        }));
    }

    public HttpClient ClientFor(string? token)
    {
        var client = _factory.CreateClient();
        if (token is not null)
        {
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        }

        return client;
    }

    public HttpClient Shopper() => ClientFor(ApiTokenHelper.GetNormalUserToken());

    public Task<HttpResponseMessage> SubscribeAsync(string planHandle) =>
        Shopper().PostAsJsonAsync("api/subscriptions", new { planHandle });

    public async Task<int> SweepAsync()
    {
        await using var scope = _factory.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<ISubscriptionBillingService>().SettleOpenClaimsAsync();
    }

    public List<BillingClaim> Claims(string kind)
    {
        using var scope = _factory.Services.CreateScope();
        return scope.ServiceProvider.GetRequiredService<CatalogContext>().BillingClaims.Where(c => c.Kind == kind).ToList();
    }

    public void Dispose()
    {
        _factory.Dispose();
        _baseFactory.Dispose();
    }
}

public class ShiftableClock : TimeProvider
{
    private TimeSpan _shift;

    public void Advance(TimeSpan by) => _shift += by;

    public override DateTimeOffset GetUtcNow() => base.GetUtcNow() + _shift;
}
