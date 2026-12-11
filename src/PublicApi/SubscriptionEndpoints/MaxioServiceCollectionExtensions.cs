using System;
using System.Net.Http;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Core.Configuration;
using MaxioAdvancedBilling.Servers;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public static class MaxioServiceCollectionExtensions
{
    /// <summary>
    /// Registers the Maxio client from the "Maxio:" section. The host refuses to start when ApiKey,
    /// Subdomain or ProductFamilyHandle is missing/blank. Secrets are read once; rotation needs a restart.
    /// </summary>
    public static IServiceCollection AddMaxioSubscriptions(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<MaxioSettings>()
            .Bind(configuration.GetSection(MaxioSettings.SectionName))
            .Validate(s => !string.IsNullOrWhiteSpace(s.ApiKey), $"{MaxioSettings.SectionName}:ApiKey is not configured.")
            .Validate(s => !string.IsNullOrWhiteSpace(s.Subdomain), $"{MaxioSettings.SectionName}:Subdomain is not configured.")
            .Validate(s => !string.IsNullOrWhiteSpace(s.ProductFamilyHandle), $"{MaxioSettings.SectionName}:ProductFamilyHandle is not configured.")
            .Validate(s => string.IsNullOrWhiteSpace(s.BaseUrl) ||
                           (Uri.TryCreate(s.BaseUrl, UriKind.Absolute, out var u) && (u.Scheme == "http" || u.Scheme == "https")),
                $"{MaxioSettings.SectionName}:BaseUrl must be an absolute http(s) URL when set.")
            .ValidateOnStart();

        services.AddMaxioAdvancedBillingClient(options =>
            {
                var settings = configuration.GetSection(MaxioSettings.SectionName).Get<MaxioSettings>() ?? new MaxioSettings();
                options.Environment = ServerEnvironment.Us;
                options.BasicAuth = new BasicAuthCredentials { Username = settings.ApiKey!, Password = "x" };
                options.Server.Production.Us.Site = settings.Subdomain!;
                if (!string.IsNullOrWhiteSpace(settings.BaseUrl))
                    options.Server.Production.Us.BaseUrl = settings.BaseUrl!;
                options.Timeout = TimeSpan.FromSeconds(10); // per attempt; the whole call is bounded in the service
                options.Retry = new RetryOptions
                {
                    MaxRetries = 2,
                    Delay = TimeSpan.FromSeconds(1),
                };
                // Request bodies carry customer personal data: never logged.
                options.Logging = options.Logging with { LogRequestBody = false, LogRequestHeaders = false };
            })
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            });

        services.AddSingleton<Converge>();
        services.AddScoped<MaxioSubscriptionService>();
        return services;
    }
}
