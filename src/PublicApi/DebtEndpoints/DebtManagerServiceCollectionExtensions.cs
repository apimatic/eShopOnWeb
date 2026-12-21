using System;
using Microsoft.eShopWeb.PublicApi.DebtEndpoints.Spinwheel;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Microsoft.eShopWeb.PublicApi.DebtEndpoints;

public static class DebtManagerServiceCollectionExtensions
{
    /// <summary>
    /// Registers everything the Spinwheel-backed debt manager needs: settings bound from the
    /// "Spinwheel" configuration section, a pooled HTTP client (so sockets and DNS stay healthy
    /// across the weeks the process runs), the orchestration service, and the process-wide link
    /// and refresh stores.
    /// </summary>
    public static IServiceCollection AddDebtManager(this IServiceCollection services, IConfiguration configuration)
    {
        services.Configure<SpinwheelSettings>(configuration.GetSection("Spinwheel"));

        services.AddHttpClient<ISpinwheelClient, SpinwheelClient>(client =>
        {
            // Individual calls are kept short; the refresh endpoint's longer wait is made up of
            // many quick polls, not one long request.
            client.Timeout = TimeSpan.FromSeconds(30);
        });

        services.AddScoped<DebtService>();
        services.AddSingleton<ILinkedUserStore, InMemoryLinkedUserStore>();
        services.AddSingleton<RefreshCoordinator>();

        return services;
    }
}
