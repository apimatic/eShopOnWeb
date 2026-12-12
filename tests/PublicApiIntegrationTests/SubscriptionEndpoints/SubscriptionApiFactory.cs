using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.eShopWeb.ApplicationCore.Constants;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

/// <summary>
/// Hosts PublicApi with the Maxio SDK's HTTP pipeline pointed at <see cref="FakeMaxio"/>, so no test
/// ever reaches a real Maxio site (the test configuration's base URL is a loopback discard port too).
/// </summary>
public sealed class SubscriptionApiFactory : WebApplicationFactory<Program>
{
    private readonly Dictionary<string, string?> _settings;

    public SubscriptionApiFactory(Dictionary<string, string?>? settings = null)
    {
        _settings = settings ?? new Dictionary<string, string?>();
    }

    public FakeMaxio Maxio { get; } = new();

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(_settings));
        builder.ConfigureTestServices(services =>
            services.AddHttpClient(MaxioAdvancedBilling.ServiceCollectionExtensions.HttpClientName)
                .ConfigurePrimaryHttpMessageHandler(() => Maxio));
    }

    /// <summary>Registers a brand-new shopper and returns an authenticated client for them.</summary>
    public async Task<(HttpClient Client, string UserName)> NewShopperClientAsync()
    {
        var userName = $"shopper-{Guid.NewGuid():N}@example.com";
        using (var scope = Services.CreateScope())
        {
            var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
            var result = await users.CreateAsync(new ApplicationUser { UserName = userName, Email = userName }, AuthorizationConstants.DEFAULT_PASSWORD);
            if (!result.Succeeded)
            {
                throw new InvalidOperationException("Could not create the test shopper.");
            }
        }

        string token;
        using (var scope = Services.CreateScope())
        {
            token = await scope.ServiceProvider.GetRequiredService<ITokenClaimsService>().GetTokenAsync(userName);
        }

        var client = CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return (client, userName);
    }
}
