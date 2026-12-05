using System;
using System.Net.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Servers;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>Bound from the "Maxio:" configuration section.</summary>
public class MaxioSettings
{
    public const string SECTION = "Maxio";

    public string? ApiKey { get; set; }
    public string? Subdomain { get; set; }
    public string? Environment { get; set; }
    /// <summary>Optional override: used verbatim as the API base address when set.</summary>
    public string? BaseUrl { get; set; }

    public static bool TryParseEnvironment(string? value, out bool isEu)
    {
        isEu = false;
        if (string.Equals(value?.Trim(), "US", StringComparison.OrdinalIgnoreCase)) return true;
        if (string.Equals(value?.Trim(), "EU", StringComparison.OrdinalIgnoreCase)) { isEu = true; return true; }
        return false;
    }
}

public static class MaxioServiceCollectionExtensions
{
    /// <summary>Registers settings (validated at startup), the singleton Maxio client and the billing service.</summary>
    public static IServiceCollection AddMaxioBilling(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<MaxioSettings>()
            .Bind(configuration.GetSection(MaxioSettings.SECTION))
            .Validate(s => !string.IsNullOrWhiteSpace(s.ApiKey), "Maxio:ApiKey is missing or blank.")
            .Validate(s => !string.IsNullOrWhiteSpace(s.Subdomain), "Maxio:Subdomain is missing or blank.")
            .Validate(s => MaxioSettings.TryParseEnvironment(s.Environment, out _), "Maxio:Environment must be US or EU.")
            .ValidateOnStart();

        services.AddHttpClient(MaxioAdvancedBilling.ServiceCollectionExtensions.HttpClientName, c => c.Timeout = System.Threading.Timeout.InfiniteTimeSpan)
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromMinutes(5) });

        // Built once, when first resolved: a rotated secret needs a process restart.
        services.AddSingleton(sp =>
        {
            var s = sp.GetRequiredService<IOptions<MaxioSettings>>().Value;
            MaxioSettings.TryParseEnvironment(s.Environment, out var isEu);
            var options = new MaxioAdvancedBillingClientOptions
            {
                Environment = isEu ? ServerEnvironment.Eu : ServerEnvironment.Us,
                BasicAuth = new BasicAuthCredentials { Username = s.ApiKey!, Password = "x" },
                Timeout = TimeSpan.FromSeconds(30), // per attempt; the endpoint bounds the whole call
            };
            options.Logging = options.Logging with { LoggerFactory = sp.GetRequiredService<ILoggerFactory>() };
            var prod = options.Server.Production;
            if (isEu)
            {
                prod.Eu.Site = s.Subdomain!;
                if (!string.IsNullOrWhiteSpace(s.BaseUrl)) prod.Eu.BaseUrl = s.BaseUrl;
            }
            else
            {
                prod.Us.Site = s.Subdomain!;
                if (!string.IsNullOrWhiteSpace(s.BaseUrl)) prod.Us.BaseUrl = s.BaseUrl;
            }
            var http = sp.GetRequiredService<IHttpClientFactory>().CreateClient(MaxioAdvancedBilling.ServiceCollectionExtensions.HttpClientName);
            return new MaxioAdvancedBillingClient(http, options);
        });

        services.AddScoped<BillingService>();
        return services;
    }
}
