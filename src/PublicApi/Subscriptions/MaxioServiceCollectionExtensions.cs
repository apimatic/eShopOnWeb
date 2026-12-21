using System;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Core.Configuration;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public static class MaxioServiceCollectionExtensions
{
    /// <summary>
    /// Binds and validates the Maxio: section (host refuses to start when it is unusable) and
    /// registers the SDK client (singleton; options are captured at first resolve, so a rotated key
    /// needs a restart) plus the subscription service.
    /// </summary>
    public static IServiceCollection AddMaxioSubscriptions(this IServiceCollection services, IConfiguration configuration)
    {
        var settings = configuration.GetSection(MaxioSettings.SectionName).Get<MaxioSettings>() ?? new MaxioSettings();

        // Fail fast at startup, naming the key but never echoing a value.
        var problem = MaxioSettings.Validate(settings);
        if (problem is not null)
        {
            throw new InvalidOperationException(problem + " Set it via user-secrets or environment (Maxio__*).");
        }

        services.AddSingleton(settings);

        services.AddMaxioAdvancedBillingClient(options =>
        {
            options.BasicAuth = new BasicAuthCredentials
            {
                Username = settings.ApiKey!,
                Password = "x" // Maxio's documented constant password for API-key Basic auth
            };
            options.Timeout = TimeSpan.FromSeconds(settings.AttemptTimeoutSeconds);
            options.Retry = new RetryOptions { MaxRetries = 2 };
            // bodies carry customer name/email: never logged. LoggerFactory is filled from the container.
            options.Logging = new LoggingOptions { LogRequestBody = false, LogRequestHeaders = false };

            if (!string.IsNullOrWhiteSpace(settings.BaseUrl))
            {
                // Verbatim override, whichever environment is selected.
                options.Server.Production.Us.BaseUrl = settings.BaseUrl!;
                options.Server.Production.Eu.BaseUrl = settings.BaseUrl!;
            }
            else
            {
                options.Server.Production.Us.Site = settings.Subdomain!;
                options.Server.Production.Eu.Site = settings.Subdomain!;
            }
        });

        services.AddScoped<ISubscriptionService, SubscriptionService>();
        return services;
    }
}
