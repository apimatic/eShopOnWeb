using System;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Core.Configuration;
using MaxioAdvancedBilling.Servers;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public static class MaxioRegistration
{
    /// <summary>Per-attempt timeout. The whole call is bounded separately by <see cref="MaxioBillingService"/>.</summary>
    public static readonly TimeSpan AttemptTimeout = TimeSpan.FromSeconds(15);

    public static IServiceCollection AddMaxioBilling(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddSingleton<IValidateOptions<MaxioSettings>, MaxioSettingsValidator>();
        services.AddOptions<MaxioSettings>()
            .Bind(configuration.GetSection(MaxioSettings.SectionName))
            .ValidateOnStart(); // the host refuses to start with missing/blank settings

        // The SDK client is a singleton: options are built once, when it is first resolved.
        services.AddMaxioAdvancedBillingClient(options =>
        {
            var settings = configuration.GetSection(MaxioSettings.SectionName).Get<MaxioSettings>() ?? new MaxioSettings();

            options.BasicAuth = new BasicAuthCredentials { Username = settings.ApiKey!, Password = "x" };
            options.Timeout = AttemptTimeout;
            // Request bodies carry customer data: never log them, and don't let MAXIO_ADVANCED_BILLING_LOG arm body logging.
            options.Logging = new LoggingOptions { LogRequestBody = false };

            var production = options.Server.Production;
            var baseUrl = string.IsNullOrWhiteSpace(settings.BaseUrl) ? null : settings.BaseUrl;
            if (settings.UsesEuEnvironment)
            {
                options.Environment = ServerEnvironment.Eu;
                if (baseUrl != null) production.Eu.BaseUrl = baseUrl;
                else production.Eu.Site = settings.Subdomain!;
            }
            else
            {
                options.Environment = ServerEnvironment.Us;
                if (baseUrl != null) production.Us.BaseUrl = baseUrl;
                else production.Us.Site = settings.Subdomain!;
            }
        });

        services.AddScoped<MaxioBillingService>();
        return services;
    }
}
