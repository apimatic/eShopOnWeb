using System;
using System.Net.Http;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

public static class MaxioServiceCollectionExtensions
{
    /// <summary>
    /// Binds the "Maxio:" section, refuses to start when a required value is missing or blank, and registers
    /// one long-lived Maxio client. The key is read once, so rotating it needs a restart.
    /// </summary>
    public static IServiceCollection AddMaxioSubscriptions(this IServiceCollection services, IConfiguration configuration)
    {
        var section = configuration.GetSection(MaxioSettings.CONFIG_NAME);
        var settings = section.Get<MaxioSettings>() ?? new MaxioSettings();
        settings.Validate();
        _ = MaxioSubscriptionService.CollectionMethodFor(settings.PaymentCollectionMethod); // fail fast on a bad value
        services.Configure<MaxioSettings>(section);

        services.AddMaxioAdvancedBillingClient(options =>
        {
            // Basic auth: username = API key, password = the literal "x" (documented by the SDK).
            options.BasicAuth = new BasicAuthCredentials { Username = settings.ApiKey!, Password = "x" };
            options.Timeout = TimeSpan.FromSeconds(settings.AttemptTimeoutSeconds);
            options.Server.Production.Us.Site = settings.Subdomain!;
            if (!string.IsNullOrWhiteSpace(settings.BaseUrl))
            {
                options.Server.Production.Us.BaseUrl = settings.BaseUrl!;
            }
        }).ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
        {
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        });

        services.AddSingleton<Converge>();
        services.AddScoped<IMaxioSubscriptionService, MaxioSubscriptionService>();
        return services;
    }
}
