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

/// <summary>PublicApi with Maxio replaced by <see cref="FakeMaxio"/>.</summary>
public sealed class SubscriptionApiFactory : WebApplicationFactory<Program>
{
    private readonly Dictionary<string, string?> _settings = new()
    {
        ["Maxio:ApiKey"] = "test-api-key",
        ["Maxio:Subdomain"] = "unused",
        ["Maxio:ProductFamilyHandle"] = "test-family",
        ["Maxio:BaseUrl"] = "http://maxio.test/api-root",
        ["Maxio:Environment"] = "US"
    };

    public SubscriptionApiFactory()
    {
    }

    public SubscriptionApiFactory(string key, string? value)
    {
        _settings[key] = value;
    }

    public FakeMaxio Maxio { get; } = new();

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(_settings));
        builder.ConfigureTestServices(services => services
            .AddHttpClient(MaxioAdvancedBilling.ServiceCollectionExtensions.HttpClientName)
            .ConfigurePrimaryHttpMessageHandler(() => Maxio));
    }

    public HttpClient NewAnonymousClient() => CreateClient(new WebApplicationFactoryClientOptions
    {
        BaseAddress = new Uri("https://localhost"),
        AllowAutoRedirect = false
    });

    /// <summary>A client signed in as a new user, so that tests do not see each other's subscriptions.</summary>
    public async Task<(HttpClient Client, string UserName)> NewShopperAsync()
    {
        var userName = $"shopper-{Guid.NewGuid():N}@example.com";
        var client = NewAnonymousClient();

        using var scope = Services.CreateScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
        var created = await users.CreateAsync(new ApplicationUser { UserName = userName, Email = userName },
            AuthorizationConstants.DEFAULT_PASSWORD);
        if (!created.Succeeded)
        {
            throw new InvalidOperationException("Could not create the test user.");
        }

        var token = await scope.ServiceProvider.GetRequiredService<ITokenClaimsService>().GetTokenAsync(userName);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return (client, userName);
    }
}
