using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

/// <summary>
/// Hosts the PublicApi with placeholder Maxio configuration and the SDK's named HttpClient
/// stubbed, so the subscription endpoints can be exercised end to end without touching a
/// real Maxio site.
/// </summary>
public sealed class MaxioApiFactory : WebApplicationFactory<Program>
{
    public MaxioStubHandler Stub { get; } = new();

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        // Configuration (in-memory database + placeholder Maxio settings) comes from
        // appsettings.test.json, which the app loads via AddConfigurationFile — the same
        // mechanism the existing tests rely on. The placeholders are not real credentials,
        // and the stub handler below means they never reach a provider.

        builder.ConfigureTestServices(services =>
        {
            // Chain the stub onto the SDK's own named client (registered by
            // AddMaxioAdvancedBillingClient); no other HttpClient in the app is affected.
            services.AddHttpClient(MaxioAdvancedBilling.ServiceCollectionExtensions.HttpClientName)
                .ConfigurePrimaryHttpMessageHandler(() => Stub);
        });
    }
}