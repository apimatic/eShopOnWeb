using System;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Core.Configuration;
using MaxioAdvancedBilling.Servers;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using System.Net.Http;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>The "Maxio:" configuration section. Values come from configuration only (user-secrets locally).</summary>
public class MaxioSettings
{
    public const string SECTION = "Maxio";

    public string? ApiKey { get; set; }
    public string? Subdomain { get; set; }
    public string? Environment { get; set; }
    /// <summary>Optional. When set it is used verbatim as the API base address.</summary>
    public string? BaseUrl { get; set; }
}

public static class MaxioServiceExtensions
{
    /// <summary>
    /// Binds and validates the Maxio settings (the host refuses to start when one is missing or blank) and
    /// registers the single, shared Maxio client. Reads keep the SDK's retries; every write turns its own off per call.
    /// </summary>
    public static IServiceCollection AddMaxioBilling(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<MaxioSettings>()
            .Bind(configuration.GetSection(MaxioSettings.SECTION))
            .Validate(s => !string.IsNullOrWhiteSpace(s.ApiKey), "Maxio:ApiKey is not configured. Set it in user-secrets or the environment (Maxio__ApiKey).")
            .Validate(s => !string.IsNullOrWhiteSpace(s.Subdomain), "Maxio:Subdomain is not configured. Set it in user-secrets or the environment (Maxio__Subdomain).")
            .Validate(s => !string.IsNullOrWhiteSpace(s.Environment), "Maxio:Environment is not configured. Set it in user-secrets or the environment (Maxio__Environment).")
            .Validate(s => string.IsNullOrWhiteSpace(s.Environment) || IsUs(s.Environment) || IsEu(s.Environment), "Maxio:Environment must be 'US' or 'EU'.")
            .Validate(s => string.IsNullOrWhiteSpace(s.BaseUrl)
                || (Uri.TryCreate(s.BaseUrl, UriKind.Absolute, out var u) && (u.Scheme == Uri.UriSchemeHttp || u.Scheme == Uri.UriSchemeHttps)),
                "Maxio:BaseUrl must be an absolute http(s) URL when set.")
            .ValidateOnStart();

        // Our own singleton wins over the SDK's TryAddSingleton; the SDK helper still supplies the named HttpClient.
        services.AddSingleton(sp =>
        {
            var settings = sp.GetRequiredService<IOptions<MaxioSettings>>().Value;   // built once; a rotated key needs a restart
            var options = new MaxioAdvancedBillingClientOptions
            {
                BasicAuth = new BasicAuthCredentials { Username = settings.ApiKey!, Password = "x" },
                Environment = IsEu(settings.Environment!) ? ServerEnvironment.Eu : ServerEnvironment.Us,
                Timeout = TimeSpan.FromSeconds(8),                          // per attempt
                Retry = new RetryOptions { MaxRetries = 2 },                // reads keep retries; writes pass MaxRetries = 0
                TimeProvider = sp.GetService<TimeProvider>() ?? TimeProvider.System
            };
            options.Server.Production.Us.Site = settings.Subdomain!;
            options.Server.Production.Eu.Site = settings.Subdomain!;
            if (!string.IsNullOrWhiteSpace(settings.BaseUrl))
            {
                options.Server.Production.Us.BaseUrl = settings.BaseUrl;    // used verbatim
                options.Server.Production.Eu.BaseUrl = settings.BaseUrl;
            }
            options.Logging = new MaxioAdvancedBilling.Core.Configuration.LoggingOptions { LoggerFactory = sp.GetRequiredService<ILoggerFactory>() };   // never the env-var driven logger; no body logging
            var http = sp.GetRequiredService<IHttpClientFactory>().CreateClient(MaxioAdvancedBilling.ServiceCollectionExtensions.HttpClientName);
            return new MaxioAdvancedBillingClient(http, options);
        });
        services.AddMaxioAdvancedBillingClient();
        return services;
    }

    private static bool IsUs(string v) => v.Trim().Equals("us", StringComparison.OrdinalIgnoreCase);
    private static bool IsEu(string v) => v.Trim().Equals("eu", StringComparison.OrdinalIgnoreCase);
}
