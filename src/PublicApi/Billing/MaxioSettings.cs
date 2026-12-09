using System;
using System.Collections.Generic;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Core.Configuration;
using MaxioAdvancedBilling.Servers;
using Microsoft.Extensions.Logging;
using System.Net.Http;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>Bound from the "Maxio:" configuration section.</summary>
public class MaxioSettings
{
    public const string SectionName = "Maxio";

    public string? ApiKey { get; set; }
    public string? Subdomain { get; set; }
    public string? Environment { get; set; }
    /// <summary>Optional override; when set it is used verbatim as the API base address.</summary>
    public string? BaseUrl { get; set; }

    public ServerEnvironment ResolveEnvironment() =>
        string.Equals(Environment?.Trim(), "EU", StringComparison.OrdinalIgnoreCase) ? ServerEnvironment.Eu : ServerEnvironment.Us;
}

public class MaxioSettingsValidator : IValidateOptions<MaxioSettings>
{
    public ValidateOptionsResult Validate(string? name, MaxioSettings s)
    {
        var errors = new List<string>();
        if (string.IsNullOrWhiteSpace(s.ApiKey)) errors.Add("Maxio:ApiKey is not configured.");
        if (string.IsNullOrWhiteSpace(s.Subdomain)) errors.Add("Maxio:Subdomain is not configured.");
        var env = s.Environment?.Trim();
        if (string.IsNullOrWhiteSpace(env)) errors.Add("Maxio:Environment is not configured.");
        else if (!string.Equals(env, "US", StringComparison.OrdinalIgnoreCase) && !string.Equals(env, "EU", StringComparison.OrdinalIgnoreCase))
            errors.Add("Maxio:Environment must be US or EU.");
        if (!string.IsNullOrWhiteSpace(s.BaseUrl) && !Uri.IsWellFormedUriString(s.BaseUrl, UriKind.Absolute))
            errors.Add("Maxio:BaseUrl must be an absolute URL when set.");
        return errors.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(errors);
    }
}

public static class MaxioServiceCollectionExtensions
{
    public static IServiceCollection AddMaxioBilling(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<MaxioSettings>().Bind(configuration.GetSection(MaxioSettings.SectionName)).ValidateOnStart();
        services.AddSingleton<IValidateOptions<MaxioSettings>, MaxioSettingsValidator>();

        services.AddMaxioAdvancedBillingClient(options =>
            {
                var settings = new MaxioSettings();
                configuration.GetSection(MaxioSettings.SectionName).Bind(settings);
                options.Environment = settings.ResolveEnvironment();
                options.BasicAuth = new BasicAuthCredentials { Username = settings.ApiKey!.Trim(), Password = "x" };
                options.Timeout = TimeSpan.FromSeconds(15);
                options.Retry = new RetryOptions { MaxRetries = 2 };
                options.Server.Production.Us.Site = settings.Subdomain!.Trim();
                options.Server.Production.Eu.Site = settings.Subdomain!.Trim();
                if (!string.IsNullOrWhiteSpace(settings.BaseUrl))
                {
                    options.Server.Production.Us.BaseUrl = settings.BaseUrl;
                    options.Server.Production.Eu.BaseUrl = settings.BaseUrl;
                }
                // Request bodies carry customer data: keep body logging off (default) and never let the
                // MAXIO_ADVANCED_BILLING_LOG variable force it on.
            })
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromMinutes(5) });

        services.AddScoped<IBillingService, BillingService>();
        return services;
    }
}
