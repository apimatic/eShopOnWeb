using System;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.eShopWeb.ApplicationCore.Billing;
using Microsoft.eShopWeb.ApplicationCore.Entities.BillingAggregate;
using Microsoft.eShopWeb.Infrastructure.Data;
using Microsoft.Extensions.DependencyInjection;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

/// <summary>The real PublicApi host and Maxio SDK client on top of a <see cref="FakeMaxio"/>.</summary>
public sealed class SubscriptionApplication : WebApplicationFactory<Program>
{
    public FakeMaxio Maxio { get; } = new();

    protected override void ConfigureWebHost(IWebHostBuilder builder) =>
        builder.ConfigureTestServices(services =>
        {
            services.AddHttpClient(MaxioAdvancedBilling.ServiceCollectionExtensions.HttpClientName)
                .ConfigurePrimaryHttpMessageHandler(() => Maxio);
            services.AddSingleton(new SubscriptionTimings { ConcurrentPollInterval = TimeSpan.FromMilliseconds(20) });
        });

    /// <param name="userName">Null for an anonymous caller.</param>
    public HttpClient ClientFor(string? userName)
    {
        // https, because a redirect would drop the Authorization header.
        var client = CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });
        if (userName is not null)
        {
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", ApiTokenHelper.GetUserToken(userName));
        }
        return client;
    }

    public async Task<BillingClaim?> FindClaimAsync(string reference)
    {
        using var scope = Services.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<CatalogContext>().BillingClaims
            .AsNoTracking().SingleOrDefaultAsync(c => c.Reference == reference);
    }

    /// <summary>What a restart does to the in-memory database.</summary>
    public async Task LoseLocalRecordsAsync()
    {
        using var scope = Services.CreateScope();
        var context = scope.ServiceProvider.GetRequiredService<CatalogContext>();
        context.BillingClaims.RemoveRange(await context.BillingClaims.ToListAsync());
        await context.SaveChangesAsync();
    }
}
