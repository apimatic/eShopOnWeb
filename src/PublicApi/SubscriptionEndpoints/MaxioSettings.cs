using System;
using System.Net.Http;
using System.Threading;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Servers;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Bound from the "Maxio:" configuration section. No value is hard-coded; secrets come from
/// user-secrets / environment (Maxio__ApiKey).
/// </summary>
public class MaxioSettings
{
    public const string SectionName = "Maxio";

    public string? ApiKey { get; set; }
    public string? Subdomain { get; set; }
    public string? ProductFamilyHandle { get; set; }
    /// <summary>Optional override; when set it is used verbatim as the API base address.</summary>
    public string? BaseUrl { get; set; }
    /// <summary>"US" or "EU" (from MAXIO_ENVIRONMENT); blank means US.</summary>
    public string? Environment { get; set; }

    public ServerEnvironment ResolveEnvironment() =>
        string.Equals(Environment?.Trim(), "EU", StringComparison.OrdinalIgnoreCase) ? ServerEnvironment.Eu : ServerEnvironment.Us;
}

public sealed class MaxioSettingsValidator : IValidateOptions<MaxioSettings>
{
    public ValidateOptionsResult Validate(string? name, MaxioSettings o)
    {
        // Fail fast at host start; never echo values.
        if (string.IsNullOrWhiteSpace(o.ApiKey))
            return ValidateOptionsResult.Fail("Maxio:ApiKey is not configured (set it via user-secrets or the Maxio__ApiKey environment variable).");
        if (string.IsNullOrWhiteSpace(o.ProductFamilyHandle))
            return ValidateOptionsResult.Fail("Maxio:ProductFamilyHandle is not configured.");
        if (string.IsNullOrWhiteSpace(o.Subdomain) && string.IsNullOrWhiteSpace(o.BaseUrl))
            return ValidateOptionsResult.Fail("Maxio:Subdomain is not configured (required unless Maxio:BaseUrl is set).");
        if (!string.IsNullOrWhiteSpace(o.Environment)
            && !o.Environment.Trim().Equals("US", StringComparison.OrdinalIgnoreCase)
            && !o.Environment.Trim().Equals("EU", StringComparison.OrdinalIgnoreCase))
            return ValidateOptionsResult.Fail("MAXIO_ENVIRONMENT must be US or EU.");
        return ValidateOptionsResult.Success;
    }
}

public static class MaxioServiceCollectionExtensions
{
    public static IServiceCollection AddMaxioSubscriptions(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<MaxioSettings>()
            .Bind(configuration.GetSection(MaxioSettings.SectionName))
            .Configure(s => s.Environment ??= configuration["MAXIO_ENVIRONMENT"])
            .ValidateOnStart();
        services.AddSingleton<IValidateOptions<MaxioSettings>, MaxioSettingsValidator>();

        // One long-lived client; options are captured once when first resolved (key rotation = restart).
        services.AddSingleton(sp =>
        {
            var s = sp.GetRequiredService<IOptions<MaxioSettings>>().Value;
            var options = new MaxioAdvancedBillingClientOptions
            {
                Environment = s.ResolveEnvironment(),
                Timeout = TimeSpan.FromSeconds(10), // per attempt; whole-call budget lives in SubscriptionService
                BasicAuth = new BasicAuthCredentials { Username = s.ApiKey!, Password = "x" },
                Logging = new MaxioAdvancedBilling.Core.Configuration.LoggingOptions
                {
                    LoggerFactory = sp.GetRequiredService<ILoggerFactory>(), // explicit: ignores MAXIO_ADVANCED_BILLING_LOG
                    LogRequestBody = false,
                },
            };
            if (!string.IsNullOrWhiteSpace(s.Subdomain))
            {
                options.Server.Production.Us.Site = s.Subdomain;
                options.Server.Production.Eu.Site = s.Subdomain;
            }
            if (!string.IsNullOrWhiteSpace(s.BaseUrl))
            {
                options.Server.Production.Us.BaseUrl = s.BaseUrl;
                options.Server.Production.Eu.BaseUrl = s.BaseUrl;
            }
            var http = new HttpClient(new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromMinutes(5) })
            {
                Timeout = Timeout.InfiniteTimeSpan,
            };
            return new MaxioAdvancedBillingClient(http, options);
        });
        services.AddScoped<SubscriptionService>();
        return services;
    }
}
