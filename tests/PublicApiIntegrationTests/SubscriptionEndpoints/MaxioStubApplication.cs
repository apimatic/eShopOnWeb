using System;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.eShopWeb.ApplicationCore.Constants;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.DependencyInjection;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

/// <summary>A clock the tests can move forward (to expire claim leases). Timers stay real.</summary>
public class AdjustableClock : TimeProvider
{
    public TimeSpan Offset { get; set; }
    public override DateTimeOffset GetUtcNow() => base.GetUtcNow() + Offset;
}

/// <summary>
/// PublicApi with the Maxio SDK's HttpClient pointed at <see cref="FakeMaxio"/>. The Maxio settings come from
/// appsettings.test.json (non-secret placeholders), so no request ever leaves the process.
/// </summary>
public class MaxioStubApplication : WebApplicationFactory<Program>
{
    public FakeMaxio Maxio { get; } = new();
    public AdjustableClock Clock { get; } = new();

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.ConfigureTestServices(services =>
        {
            services.AddSingleton<TimeProvider>(Clock);
            services.AddHttpClient(MaxioAdvancedBilling.ServiceCollectionExtensions.HttpClientName)
                .ConfigurePrimaryHttpMessageHandler(() => Maxio);
        });
    }

    /// <summary>Creates a fresh eShopOnWeb user (the in-memory stores are shared per process) and a client authenticated as them.</summary>
    public async Task<(HttpClient Client, string UserName)> CreateShopperClientAsync()
    {
        var userName = $"shopper-{Guid.NewGuid():N}@example.test";
        using (var scope = Services.CreateScope())
        {
            var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
            var result = await users.CreateAsync(new ApplicationUser { UserName = userName, Email = userName }, AuthorizationConstants.DEFAULT_PASSWORD);
            if (!result.Succeeded)
            {
                throw new InvalidOperationException("Could not create test user.");
            }
        }

        var client = CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", ApiTokenHelper.GetUserToken(userName));
        return (client, userName);
    }
}
