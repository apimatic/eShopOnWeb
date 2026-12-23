using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.eShopWeb.ApplicationCore.Services;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

/// <summary>The real PublicApi, with Maxio replaced at the transport and a clock that can be moved forward.</summary>
public class SubscriptionTestHost : WebApplicationFactory<Program>
{
    private class ShiftedClock : TimeProvider
    {
        public TimeSpan Offset { get; set; }
        public override DateTimeOffset GetUtcNow() => base.GetUtcNow() + Offset;
    }

    private readonly Dictionary<string, string?> _settings;
    private readonly ShiftedClock _clock = new();

    public SubscriptionTestHost(Dictionary<string, string?>? settings = null) => _settings = settings ?? new();

    public FakeMaxio Maxio { get; } = new();

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.ConfigureAppConfiguration(c => c.AddInMemoryCollection(_settings));
        builder.ConfigureServices(services =>
        {
            services.Replace(ServiceDescriptor.Singleton<TimeProvider>(_clock));
            services.AddHttpClient(MaxioAdvancedBilling.ServiceCollectionExtensions.HttpClientName)
                .ConfigurePrimaryHttpMessageHandler(() => Maxio);
        });
    }

    public void AdvanceClock(TimeSpan by) => _clock.Offset += by;

    /// <summary>The in-memory database outlives a host, so every test signs in as a user of its own.</summary>
    public async Task<string> CreateUserAsync()
    {
        using var scope = Services.CreateScope();
        var name = $"shopper-{Guid.NewGuid():N}@example.com";
        var result = await scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>()
            .CreateAsync(new ApplicationUser { UserName = name, Email = name });
        if (!result.Succeeded) throw new InvalidOperationException(result.Errors.First().Description);
        return name;
    }

    public HttpClient CreateAnonymousClient() =>
        CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });

    public HttpClient CreateClientFor(string userName)
    {
        var client = CreateAnonymousClient();
        client.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", ApiTokenHelper.CreateToken(userName, Array.Empty<string>()));
        return client;
    }

    public async Task<HttpClient> CreateShopperAsync() => CreateClientFor(await CreateUserAsync());

    public async Task SettleAbandonedClaimsAsync()
    {
        using var scope = Services.CreateScope();
        await scope.ServiceProvider.GetRequiredService<BillingWriteGuard>().SettleAbandonedAsync(default);
    }
}
