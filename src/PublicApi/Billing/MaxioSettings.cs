using System;
using System.ComponentModel.DataAnnotations;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Servers;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>Bound from the <c>Maxio:</c> configuration section (user-secrets / environment).</summary>
public class MaxioSettings
{
    public const string SectionName = "Maxio";

    public string? ApiKey { get; set; }
    public string? Subdomain { get; set; }
    public string? Environment { get; set; }
    public string? BaseUrl { get; set; }

    public ServerEnvironment ResolveEnvironment() =>
        string.IsNullOrWhiteSpace(Environment) ? ServerEnvironment.Us
        : Environment.Trim().Equals("EU", StringComparison.OrdinalIgnoreCase) ? ServerEnvironment.Eu
        : Environment.Trim().Equals("US", StringComparison.OrdinalIgnoreCase) ? ServerEnvironment.Us
        : throw new InvalidOperationException("Maxio:Environment must be US or EU");
}

internal sealed class MaxioSettingsValidator : IValidateOptions<MaxioSettings>
{
    public ValidateOptionsResult Validate(string? name, MaxioSettings o)
    {
        if (string.IsNullOrWhiteSpace(o.ApiKey)) return ValidateOptionsResult.Fail("Maxio:ApiKey is not configured");
        if (string.IsNullOrWhiteSpace(o.BaseUrl) && string.IsNullOrWhiteSpace(o.Subdomain))
            return ValidateOptionsResult.Fail("Maxio:Subdomain is not configured (and Maxio:BaseUrl is not set)");
        if (!string.IsNullOrWhiteSpace(o.BaseUrl)
            && !(Uri.TryCreate(o.BaseUrl.Replace("{site}", "site"), UriKind.Absolute, out var u)
                 && (u.Scheme == Uri.UriSchemeHttp || u.Scheme == Uri.UriSchemeHttps)))
            return ValidateOptionsResult.Fail("Maxio:BaseUrl must be an absolute http(s) URL");
        if (!string.IsNullOrWhiteSpace(o.Environment)
            && !o.Environment.Trim().Equals("US", StringComparison.OrdinalIgnoreCase)
            && !o.Environment.Trim().Equals("EU", StringComparison.OrdinalIgnoreCase))
            return ValidateOptionsResult.Fail("Maxio:Environment must be US or EU");
        return ValidateOptionsResult.Success;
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
            // Built once, when the singleton client is first resolved.
            var s = configuration.GetSection(MaxioSettings.SectionName).Get<MaxioSettings>() ?? new MaxioSettings();
            var env = s.ResolveEnvironment();
            options.Environment = env;
            options.BasicAuth = new BasicAuthCredentials { Username = s.ApiKey ?? "", Password = "x" };
            options.Timeout = TimeSpan.FromSeconds(10);
            options.Logging = options.Logging with { LogRequestBody = false };
            if (env == ServerEnvironment.Eu)
            {
                if (!string.IsNullOrWhiteSpace(s.BaseUrl)) options.Server.Production.Eu.BaseUrl = s.BaseUrl;
                else options.Server.Production.Eu.Site = s.Subdomain!;
            }
            else
            {
                if (!string.IsNullOrWhiteSpace(s.BaseUrl)) options.Server.Production.Us.BaseUrl = s.BaseUrl;
                else options.Server.Production.Us.Site = s.Subdomain!;
            }
        }).ConfigurePrimaryHttpMessageHandler(() => new System.Net.Http.SocketsHttpHandler
        {
            PooledConnectionLifetime = TimeSpan.FromMinutes(5)
        });
        services.AddScoped<MaxioBillingService>();
        return services;
    }
}
