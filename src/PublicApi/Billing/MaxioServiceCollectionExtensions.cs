using System;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Core.Configuration;
using MaxioAdvancedBilling.Servers;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public static class MaxioServiceCollectionExtensions
{
    public static IServiceCollection AddMaxioBilling(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<MaxioSettings>()
            .Bind(configuration.GetSection(MaxioSettings.SectionName))
            .ValidateDataAnnotations()
            .Validate(s => string.IsNullOrWhiteSpace(s.BaseUrl)
                           || (Uri.TryCreate(s.BaseUrl, UriKind.Absolute, out var u) && (u.Scheme == Uri.UriSchemeHttp || u.Scheme == Uri.UriSchemeHttps)),
                "Maxio:BaseUrl must be an absolute http(s) URL when set.")
            .Validate(s => s.AttemptTimeoutSeconds > 0 && s.CallBudgetSeconds > 0 && s.MaxCatalogPages > 0 && s.StaleClaimSeconds > 0,
                "Maxio timeout/budget settings must be positive.")
            .ValidateOnStart();

        // Client is a singleton: options are captured on first resolve, so a rotated key needs a restart.
        services.AddMaxioAdvancedBillingClient(options =>
            {
                // Resolved lazily at first use; ValidateOnStart has already guaranteed the values are present.
                var s = configuration.GetSection(MaxioSettings.SectionName).Get<MaxioSettings>() ?? new MaxioSettings();
                options.Environment = ServerEnvironment.Us;
                options.BasicAuth = new BasicAuthCredentials { Username = s.ApiKey!, Password = "x" };
                options.Server.Production.Us.Site = s.Subdomain!;
                if (!string.IsNullOrWhiteSpace(s.BaseUrl))
                {
                    options.Server.Production.Us.BaseUrl = s.BaseUrl!;
                }
                options.Timeout = TimeSpan.FromSeconds(s.AttemptTimeoutSeconds);
                options.Retry = new RetryOptions { MaxRetries = 2 };
                // Request bodies carry customer PII: never log them or headers.
                options.Logging = new LoggingOptions
                {
                    LogRequestBody = false,
                    LogRequestHeaders = false,
                    LogResponseHeaders = false,
                };
            })
            .ConfigurePrimaryHttpMessageHandler(() => new System.Net.Http.SocketsHttpHandler
            {
                PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            });

        services.AddScoped<MaxioBillingService>();
        return services;
    }
}
