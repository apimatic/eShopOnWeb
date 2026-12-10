using System;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Servers;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.BillingEndpoints;

/// <summary>Bound from the <c>Maxio:</c> configuration section.</summary>
public class MaxioSettings
{
    public const string SectionName = "Maxio";

    public string? ApiKey { get; set; }
    public string? Subdomain { get; set; }
    public string? Environment { get; set; }
    /// <summary>Optional. When set it is used verbatim as the API base address.</summary>
    public string? BaseUrl { get; set; }

    public static bool IsEu(string? environment) => string.Equals(environment?.Trim(), "EU", StringComparison.OrdinalIgnoreCase);

    public static bool IsValid(MaxioSettings s) =>
        !string.IsNullOrWhiteSpace(s.ApiKey)
        && !string.IsNullOrWhiteSpace(s.Subdomain)
        && (string.Equals(s.Environment?.Trim(), "US", StringComparison.OrdinalIgnoreCase) || IsEu(s.Environment))
        && (string.IsNullOrWhiteSpace(s.BaseUrl)
            || (Uri.TryCreate(s.BaseUrl, UriKind.Absolute, out var u) && (u.Scheme == "https" || u.Scheme == "http")));
}

public static class MaxioServiceCollectionExtensions
{
    public static IServiceCollection AddMaxioBilling(this IServiceCollection services, IConfiguration configuration)
    {
        var section = configuration.GetSection(MaxioSettings.SectionName);
        services.AddOptions<MaxioSettings>()
            .Bind(section)
            .Validate(MaxioSettings.IsValid,
                "Maxio:ApiKey, Maxio:Subdomain and Maxio:Environment (US or EU) are required; Maxio:BaseUrl, when set, must be an absolute URL.")
            .ValidateOnStart();

        // Options are read once, when the client is first resolved: a rotated key needs a restart.
        services.AddMaxioAdvancedBillingClient(options =>
            {
                var s = section.Get<MaxioSettings>() ?? new MaxioSettings();
                options.BasicAuth = new BasicAuthCredentials { Username = s.ApiKey!, Password = "x" };
                options.Timeout = TimeSpan.FromSeconds(15);
                options.Retry = options.Retry with { MaxRetries = 2 };
                // Explicit factory: keeps MAXIO_ADVANCED_BILLING_LOG=trace from enabling body logging
                // (bodies carry shopper e-mail addresses).
                options.Logging = options.Logging with { LoggerFactory = NullLoggerFactory.Instance, LogRequestBody = false };
                options.Environment = MaxioSettings.IsEu(s.Environment) ? ServerEnvironment.Eu : ServerEnvironment.Us;
                options.Server.Production.Us.Site = s.Subdomain!;
                options.Server.Production.Eu.Site = s.Subdomain!;
                if (!string.IsNullOrWhiteSpace(s.BaseUrl))
                {
                    options.Server.Production.Us.BaseUrl = s.BaseUrl;
                    options.Server.Production.Eu.BaseUrl = s.BaseUrl;
                }
            })
            .ConfigurePrimaryHttpMessageHandler(() => new System.Net.Http.SocketsHttpHandler
            {
                PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            });

        services.AddScoped<BillingService>();
        return services;
    }
}
