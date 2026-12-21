using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.eShopWeb.Infrastructure.Maxio;
using Xunit;

namespace Microsoft.eShopWeb.UnitTests.Infrastructure.Maxio;

public class MaxioDependenciesTests
{
    [Fact]
    public void ConfigureServices_ResolvesBillingService_WhenConfigured()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Maxio:ApiKey"] = "test-api-key",
                ["Maxio:Subdomain"] = "test-site",
                ["Maxio:ProductFamilyHandle"] = "test-family"
            })
            .Build();

        var services = new ServiceCollection();
        services.AddSingleton(typeof(IAppLogger<>), typeof(NoOpAppLogger<>));
        MaxioDependencies.ConfigureServices(configuration, services);

        using var provider = services.BuildServiceProvider();

        // Resolving the service forces the typed HttpClient (and therefore
        // base-address/auth configuration) to be constructed. No request is
        // made, so this stays offline.
        var billingService = provider.GetRequiredService<ISubscriptionBillingService>();

        Assert.IsType<MaxioSubscriptionService>(billingService);
    }

    private class NoOpAppLogger<T> : IAppLogger<T>
    {
        public void LogInformation(string message, params object[] args)
        {
        }

        public void LogWarning(string message, params object[] args)
        {
        }
    }

    [Fact]
    public void ConfigureServices_Unconfigured_ThrowsOnFirstResolution()
    {
        var configuration = new ConfigurationBuilder().Build();

        var services = new ServiceCollection();
        services.AddSingleton(typeof(IAppLogger<>), typeof(NoOpAppLogger<>));
        MaxioDependencies.ConfigureServices(configuration, services);

        using var provider = services.BuildServiceProvider();

        Assert.Throws<Microsoft.eShopWeb.ApplicationCore.Exceptions.BillingNotConfiguredException>(
            () => provider.GetRequiredService<ISubscriptionBillingService>());
    }
}