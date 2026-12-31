using System;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.DependencyInjection;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

/// <summary>A clock that can be moved forward; timers keep running in real time.</summary>
public class AdjustableClock : TimeProvider
{
    public TimeSpan Offset { get; set; }

    public override DateTimeOffset GetUtcNow() => base.GetUtcNow() + Offset;
}

/// <summary>The real PublicApi host with the billing API replaced by <see cref="FakeBillingServer"/>.</summary>
public sealed class SubscriptionTestHost : IDisposable
{
    private readonly WebApplicationFactory<Program> _factory;

    public FakeBillingServer Billing { get; } = new();
    public AdjustableClock Clock { get; } = new();

    public SubscriptionTestHost()
    {
        _factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            builder.ConfigureTestServices(services =>
            {
                services.AddSingleton<TimeProvider>(Clock);
                services.AddHttpClient(MaxioAdvancedBilling.ServiceCollectionExtensions.HttpClientName)
                    .ConfigurePrimaryHttpMessageHandler(() => Billing);
            }));
    }

    public HttpClient AnonymousClient() =>
        _factory.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });

    /// <summary>A client signed in as a newly registered shopper, so tests do not share state.</summary>
    public async Task<HttpClient> NewShopperClientAsync()
    {
        var client = AnonymousClient();
        var userName = $"shopper-{Guid.NewGuid():N}@example.com";

        using var scope = _factory.Services.CreateScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        await users.CreateAsync(new ApplicationUser { UserName = userName, Email = userName }, "Pass@word1");
        var token = await scope.ServiceProvider.GetRequiredService<ITokenClaimsService>().GetTokenAsync(userName);

        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    public void Dispose() => _factory.Dispose();
}
