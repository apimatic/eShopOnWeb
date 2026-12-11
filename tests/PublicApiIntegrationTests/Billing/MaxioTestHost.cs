using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace PublicApiIntegrationTests.Billing;

/// <summary>
/// Builds a PublicApi host whose Maxio client talks to a <see cref="FakeMaxio"/>. All Maxio settings are test
/// placeholders that override any developer user-secrets or MAXIO_* variables, so tests are deterministic and
/// never reach a real Maxio site.
/// </summary>
public static class MaxioTestHost
{
    public const string TestFamilyHandle = "test-family";
    public const string TestBaseUrl = "https://maxio.test.invalid";

    public static Dictionary<string, string?> TestSettings() => new()
    {
        ["Maxio:ApiKey"] = "test-api-key-not-a-secret",
        ["Maxio:Subdomain"] = "test-site",
        ["Maxio:ProductFamilyHandle"] = TestFamilyHandle,
        ["Maxio:BaseUrl"] = TestBaseUrl,
        ["Maxio:Environment"] = "US",
    };

    public static WebApplicationFactory<Program> Create(FakeMaxio fake, Action<Dictionary<string, string?>>? adjust = null)
    {
        var settings = TestSettings();
        adjust?.Invoke(settings);

        return new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(settings));
            builder.ConfigureTestServices(services =>
                services.AddHttpClient(MaxioAdvancedBilling.ServiceCollectionExtensions.HttpClientName)
                    .ConfigurePrimaryHttpMessageHandler(() => fake));
        });
    }

    /// <summary>Creates a fresh Identity user (so each test has its own billing identity) and returns an authorized client.</summary>
    public static async Task<(HttpClient Client, string UserName)> NewShopperAsync(WebApplicationFactory<Program> factory)
    {
        var userName = $"shopper-{Guid.NewGuid():N}@example.com";
        using (var scope = factory.Services.CreateScope())
        {
            var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
            var result = await users.CreateAsync(new ApplicationUser { UserName = userName, Email = userName }, "Pass@word1");
            if (!result.Succeeded) throw new InvalidOperationException("could not create test user");
        }

        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", ApiTokenHelper.CreateToken(userName));
        return (client, userName);
    }
}
