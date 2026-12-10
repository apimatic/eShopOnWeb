using System;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Servers;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>Bound from the "Maxio" configuration section (Maxio:ApiKey, Maxio:Subdomain, Maxio:Environment, Maxio:BaseUrl).</summary>
public class MaxioSettings
{
    public const string SectionName = "Maxio";

    public string? ApiKey { get; set; }
    public string? Subdomain { get; set; }
    public string? Environment { get; set; }
    /// <summary>Optional. When set it is used verbatim as the API base address.</summary>
    public string? BaseUrl { get; set; }

    public ServerEnvironment ParsedEnvironment =>
        string.Equals(Environment?.Trim(), "EU", StringComparison.OrdinalIgnoreCase) ? ServerEnvironment.Eu : ServerEnvironment.Us;
}

public class MaxioSettingsValidator : IValidateOptions<MaxioSettings>
{
    public ValidateOptionsResult Validate(string? name, MaxioSettings o)
    {
        if (string.IsNullOrWhiteSpace(o.ApiKey))
            return ValidateOptionsResult.Fail("Maxio:ApiKey is not configured (set it in user-secrets or the environment).");
        if (string.IsNullOrWhiteSpace(o.Subdomain))
            return ValidateOptionsResult.Fail("Maxio:Subdomain is not configured.");
        if (!string.Equals(o.Environment?.Trim(), "US", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(o.Environment?.Trim(), "EU", StringComparison.OrdinalIgnoreCase))
            return ValidateOptionsResult.Fail("Maxio:Environment must be US or EU.");
        if (!string.IsNullOrWhiteSpace(o.BaseUrl)
            && !(Uri.TryCreate(o.BaseUrl, UriKind.Absolute, out var u) && (u.Scheme == "http" || u.Scheme == "https")))
            return ValidateOptionsResult.Fail("Maxio:BaseUrl must be an absolute http(s) URL when set.");
        return ValidateOptionsResult.Success;
    }
}

public static class MaxioServiceCollectionExtensions
{
    public static IServiceCollection AddMaxioBilling(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<MaxioSettings>().Bind(configuration.GetSection(MaxioSettings.SectionName)).ValidateOnStart();
        services.AddSingleton<IValidateOptions<MaxioSettings>, MaxioSettingsValidator>();

        // Read once at registration; the client is a singleton so a rotated key needs a restart.
        var settings = configuration.GetSection(MaxioSettings.SectionName).Get<MaxioSettings>() ?? new MaxioSettings();

        services.AddMaxioAdvancedBillingClient(options =>
        {
            options.Environment = settings.ParsedEnvironment;
            options.BasicAuth = new BasicAuthCredentials { Username = settings.ApiKey ?? "", Password = "x" };
            options.Timeout = TimeSpan.FromSeconds(10);
            options.Retry = new MaxioAdvancedBilling.Core.Configuration.RetryOptions { MaxRetries = 2 };
            options.Logging = new MaxioAdvancedBilling.Core.Configuration.LoggingOptions
            {
                LoggerFactory = Microsoft.Extensions.Logging.Abstractions.NullLoggerFactory.Instance,
                LogRequestBody = false,
            };
            if (!string.IsNullOrWhiteSpace(settings.BaseUrl))
            {
                options.Server.Production.Us.BaseUrl = settings.BaseUrl!;
                options.Server.Production.Eu.BaseUrl = settings.BaseUrl!;
            }
            else
            {
                options.Server.Production.Us.Site = settings.Subdomain ?? "";
                options.Server.Production.Eu.Site = settings.Subdomain ?? "";
            }
        }).ConfigurePrimaryHttpMessageHandler(() => new System.Net.Http.SocketsHttpHandler
        {
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        });

        services.AddSingleton<Converge>();
        services.AddSingleton<BillingService>();
        return services;
    }
}
