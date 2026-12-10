using System;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Core.Configuration;
using MaxioAdvancedBilling.Servers;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>Bound from the "Maxio:" configuration section.</summary>
public class MaxioSettings
{
    public const string SectionName = "Maxio";
    public const string SdkPlaceholderSubdomain = "subdomain";

    public string? ApiKey { get; set; }
    public string? Subdomain { get; set; }
    public string? Environment { get; set; }
    public string? BaseUrl { get; set; }

    public static ServerEnvironment ParseEnvironment(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return ServerEnvironment.Us;
        if (value.Trim().Equals("US", StringComparison.OrdinalIgnoreCase)) return ServerEnvironment.Us;
        if (value.Trim().Equals("EU", StringComparison.OrdinalIgnoreCase)) return ServerEnvironment.Eu;
        throw new InvalidOperationException("Maxio:Environment must be 'US' or 'EU'.");
    }
}

public static class MaxioServiceCollectionExtensions
{
    public static IServiceCollection AddMaxioBilling(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<MaxioSettings>()
            .Bind(configuration.GetSection(MaxioSettings.SectionName))
            .Validate(s => !string.IsNullOrWhiteSpace(s.ApiKey), "Maxio:ApiKey is not configured.")
            .Validate(s => !string.IsNullOrWhiteSpace(s.Subdomain)
                           && !string.Equals(s.Subdomain.Trim(), MaxioSettings.SdkPlaceholderSubdomain, StringComparison.OrdinalIgnoreCase),
                "Maxio:Subdomain is not configured.")
            .Validate(s =>
            {
                try { MaxioSettings.ParseEnvironment(s.Environment); return true; }
                catch (InvalidOperationException) { return false; }
            }, "Maxio:Environment must be 'US' or 'EU'.")
            .Validate(s => string.IsNullOrWhiteSpace(s.BaseUrl) || Uri.TryCreate(s.BaseUrl, UriKind.Absolute, out _),
                "Maxio:BaseUrl must be an absolute URL when set.")
            .ValidateOnStart();

        // The callback runs once, when the client is first resolved; a rotated key needs a restart.
        services.AddMaxioAdvancedBillingClient(options =>
            {
                var s = configuration.GetSection(MaxioSettings.SectionName).Get<MaxioSettings>() ?? new MaxioSettings();
                options.Environment = MaxioSettings.ParseEnvironment(s.Environment);
                options.BasicAuth = new BasicAuthCredentials { Username = s.ApiKey!.Trim(), Password = "x" };
                options.Server.Production.Us.Site = s.Subdomain!.Trim();
                options.Server.Production.Eu.Site = s.Subdomain!.Trim();
                if (!string.IsNullOrWhiteSpace(s.BaseUrl))
                {
                    options.Server.Production.Us.BaseUrl = s.BaseUrl.Trim();
                    options.Server.Production.Eu.BaseUrl = s.BaseUrl.Trim();
                }
                options.Timeout = TimeSpan.FromSeconds(15); // per attempt; the whole call is bounded in BillingService
                options.Retry = new RetryOptions { MaxRetries = 2 };
            })
            .ConfigurePrimaryHttpMessageHandler(() => new System.Net.Http.SocketsHttpHandler
            {
                PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            });

        services.AddScoped<BillingService>();
        return services;
    }
}
