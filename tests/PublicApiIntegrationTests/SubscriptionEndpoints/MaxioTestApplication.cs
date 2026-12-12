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
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

/// <summary>
/// PublicApi with a fake Maxio behind the SDK's named HttpClient. No test traffic reaches a real Maxio site.
/// </summary>
public sealed class MaxioTestApplication : WebApplicationFactory<Program>
{
    public FakeMaxio Maxio { get; } = new();

    public Dictionary<string, string?> Settings { get; } = new()
    {
        ["Maxio:ApiKey"] = "test-api-key",
        ["Maxio:Subdomain"] = "test-site",
        ["Maxio:ProductFamilyHandle"] = FakeMaxio.FamilyHandle,
        ["Maxio:BaseUrl"] = "https://" + FakeMaxio.Host,
        ["Maxio:ReadMaxRetries"] = "0",
        ["Maxio:PlanCacheSeconds"] = "0",
    };

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.ConfigureAppConfiguration((_, configuration) => configuration.AddInMemoryCollection(Settings));
        builder.ConfigureTestServices(services =>
            services.AddHttpClient(MaxioAdvancedBilling.ServiceCollectionExtensions.HttpClientName)
                .ConfigurePrimaryHttpMessageHandler(() => Maxio));
    }

    /// <summary>Creates a fresh Identity user (isolates tests that share the in-memory stores) and a client carrying its JWT.</summary>
    public async Task<(HttpClient Client, string UserName)> NewShopperAsync()
    {
        var userName = $"shopper-{Guid.NewGuid():N}@example.com";
        using (var scope = Services.CreateScope())
        {
            var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
            var result = await users.CreateAsync(new ApplicationUser { UserName = userName, Email = userName }, AuthorizationConstants.DEFAULT_PASSWORD);
            if (!result.Succeeded) throw new InvalidOperationException("could not create test user");
        }

        var client = CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", ApiTokenHelper.GetTokenFor(userName));
        return (client, userName);
    }
}
