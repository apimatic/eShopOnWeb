using System;
using System.Net.Http;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Core.Configuration;
using MaxioAdvancedBilling.Servers;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>Bound from the "Maxio" configuration section.</summary>
public sealed class MaxioSettings
{
    public const string SectionName = "Maxio";

    public string? ApiKey { get; set; }
    public string? Subdomain { get; set; }
    public string? Environment { get; set; }
    /// <summary>Optional. When set it is the API's base address, used verbatim.</summary>
    public string? BaseUrl { get; set; }

    /// <summary>Returns the first problem with the settings (naming the key, never the value), or null.</summary>
    public string? Validate()
    {
        if (string.IsNullOrWhiteSpace(ApiKey)) return $"{SectionName}:ApiKey is not configured";
        if (string.IsNullOrWhiteSpace(Subdomain)) return $"{SectionName}:Subdomain is not configured";
        if (string.IsNullOrWhiteSpace(Environment)) return $"{SectionName}:Environment is not configured";
        if (!Environment.Trim().Equals("US", StringComparison.OrdinalIgnoreCase)
            && !Environment.Trim().Equals("EU", StringComparison.OrdinalIgnoreCase))
            return $"{SectionName}:Environment must be US or EU";
        if (!string.IsNullOrWhiteSpace(BaseUrl) && !Uri.TryCreate(BaseUrl.Trim(), UriKind.Absolute, out _))
            return $"{SectionName}:BaseUrl is not an absolute URL";
        return null;
    }
}

public static class MaxioServiceCollectionExtensions
{
    private const string HttpClientName = "MaxioBilling";

    /// <summary>Registers the Maxio SDK client (a singleton, built once on first use) and the billing services.</summary>
    public static IServiceCollection AddMaxioBilling(this IServiceCollection services, IConfiguration configuration)
    {
        var settings = configuration.GetSection(MaxioSettings.SectionName).Get<MaxioSettings>() ?? new MaxioSettings();
        // Fail fast: refuse to start rather than discover a missing credential on the first call.
        var problem = settings.Validate();
        if (problem is not null)
            throw new InvalidOperationException(problem + ". Set it with user-secrets or environment configuration before starting the app.");

        services.AddSingleton(settings);
        services.AddHttpClient(HttpClientName, c => c.Timeout = System.Threading.Timeout.InfiniteTimeSpan)
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                PooledConnectionLifetime = TimeSpan.FromMinutes(5)
            });
        services.AddSingleton(sp =>
        {
            var s = sp.GetRequiredService<MaxioSettings>();
            var options = new MaxioAdvancedBillingClientOptions
            {
                BasicAuth = new BasicAuthCredentials { Username = s.ApiKey!.Trim(), Password = "x" },
                Timeout = TimeSpan.FromSeconds(15),
                Retry = new RetryOptions { MaxRetries = 2 },
                Logging = new LoggingOptions
                {
                    // Explicit factory: the MAXIO_ADVANCED_BILLING_LOG variable can never switch body logging on.
                    LoggerFactory = sp.GetRequiredService<ILoggerFactory>(),
                    LogRequestBody = false,
                    LogRequestHeaders = false,
                    LogResponseHeaders = false,
                },
            };
            var baseUrl = string.IsNullOrWhiteSpace(s.BaseUrl) ? null : s.BaseUrl.Trim();
            if (s.Environment!.Trim().Equals("EU", StringComparison.OrdinalIgnoreCase))
            {
                options.Environment = ServerEnvironment.Eu;
                options.Server.Production.Eu.Site = s.Subdomain!.Trim();
                if (baseUrl is not null) options.Server.Production.Eu.BaseUrl = baseUrl;
            }
            else
            {
                options.Environment = ServerEnvironment.Us;
                options.Server.Production.Us.Site = s.Subdomain!.Trim();
                if (baseUrl is not null) options.Server.Production.Us.BaseUrl = baseUrl;
            }
            var http = sp.GetRequiredService<IHttpClientFactory>().CreateClient(HttpClientName);
            return new MaxioAdvancedBillingClient(http, options);
        });
        services.AddSingleton<MaxioClaims>();
        services.AddScoped<MaxioBilling>();
        return services;
    }
}
