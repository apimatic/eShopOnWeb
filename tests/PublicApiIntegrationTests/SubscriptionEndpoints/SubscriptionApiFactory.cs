using System.Collections.Generic;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.eShopWeb.PublicApi.Billing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace PublicApiIntegrationTests.SubscriptionEndpoints;

/// <summary>
/// PublicApi host whose Maxio traffic goes to an in-process <see cref="FakeMaxio"/> — tests never reach
/// a real Maxio site and need no credentials.
/// </summary>
public sealed class SubscriptionApiFactory : WebApplicationFactory<Program>
{
    public FakeMaxio Maxio { get; } = new();

    /// <summary>Placeholder Maxio settings (no real values) that satisfy the host's fail-fast validation.</summary>
    public static Dictionary<string, string?> PlaceholderMaxioSettings(string baseUrl) => new()
    {
        ["Maxio:ApiKey"] = "test-placeholder-key",
        ["Maxio:Subdomain"] = "test-site",
        ["Maxio:ProductFamilyHandle"] = FakeMaxio.FamilyHandle,
        ["Maxio:BaseUrl"] = baseUrl,
        ["Maxio:PlanCacheSeconds"] = "0",
    };

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.ConfigureAppConfiguration((_, config) =>
            config.AddInMemoryCollection(PlaceholderMaxioSettings("https://maxio.test")));
        builder.ConfigureTestServices(services =>
            services.AddHttpClient(MaxioServiceCollectionExtensions.HttpClientName)
                .ConfigurePrimaryHttpMessageHandler(() => Maxio));
    }
}
