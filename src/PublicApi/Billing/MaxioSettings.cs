using System;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Servers;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>Bound from the "Maxio" configuration section. No value is hard-coded.</summary>
public class MaxioSettings
{
    public const string SectionName = "Maxio";

    public string? ApiKey { get; set; }
    public string? Subdomain { get; set; }
    public string? Environment { get; set; }
    /// <summary>Optional. When set it is used verbatim as the API base address.</summary>
    public string? BaseUrl { get; set; }

    public bool IsUs => string.Equals(Environment?.Trim(), "US", StringComparison.OrdinalIgnoreCase);
    public bool IsEu => string.Equals(Environment?.Trim(), "EU", StringComparison.OrdinalIgnoreCase);
}

public static class MaxioServiceExtensions
{
    public static IServiceCollection AddMaxioBilling(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<MaxioSettings>()
            .Bind(configuration.GetSection(MaxioSettings.SectionName))
            .Validate(s => !string.IsNullOrWhiteSpace(s.ApiKey), "Maxio:ApiKey is missing or blank.")
            .Validate(s => s.IsUs || s.IsEu, "Maxio:Environment must be US or EU.")
            .Validate(s => !string.IsNullOrWhiteSpace(s.BaseUrl) || !string.IsNullOrWhiteSpace(s.Subdomain),
                "Maxio:Subdomain is missing or blank (required when Maxio:BaseUrl is not set).")
            .Validate(s => string.IsNullOrWhiteSpace(s.BaseUrl) ||
                           (Uri.TryCreate(s.BaseUrl, UriKind.Absolute, out var u) && (u.Scheme == Uri.UriSchemeHttp || u.Scheme == Uri.UriSchemeHttps)),
                "Maxio:BaseUrl must be an absolute http(s) URL.")
            .ValidateOnStart();

        services.AddMaxioAdvancedBillingClient(options =>
        {
            // Built once, when the singleton client is first resolved.
            var settings = configuration.GetSection(MaxioSettings.SectionName).Get<MaxioSettings>() ?? new MaxioSettings();
            options.BasicAuth = new BasicAuthCredentials { Username = settings.ApiKey!.Trim(), Password = "x" };
            options.Timeout = TimeSpan.FromSeconds(10);
            options.Logging = options.Logging with { LogRequestBody = false };
            var hasBase = !string.IsNullOrWhiteSpace(settings.BaseUrl);
            if (settings.IsEu)
            {
                options.Environment = ServerEnvironment.Eu;
                if (hasBase) options.Server.Production.Eu.BaseUrl = settings.BaseUrl!.Trim();
                else options.Server.Production.Eu.Site = settings.Subdomain!.Trim();
            }
            else
            {
                options.Environment = ServerEnvironment.Us;
                if (hasBase) options.Server.Production.Us.BaseUrl = settings.BaseUrl!.Trim();
                else options.Server.Production.Us.Site = settings.Subdomain!.Trim();
            }
        }).ConfigurePrimaryHttpMessageHandler(() => new System.Net.Http.SocketsHttpHandler
        {
            PooledConnectionLifetime = TimeSpan.FromMinutes(5)
        });

        services.AddScoped<MaxioGateway>();
        services.AddScoped<BillingService>();
        return services;
    }
}
