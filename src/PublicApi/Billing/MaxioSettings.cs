using System;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Servers;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>Bound from the "Maxio:" configuration section.</summary>
public class MaxioSettings
{
    public const string SectionName = "Maxio";

    public string? ApiKey { get; set; }
    public string? Subdomain { get; set; }
    public string? Environment { get; set; }
    public string? BaseUrl { get; set; }

    public bool IsEu => string.Equals(Environment?.Trim(), "Eu", StringComparison.OrdinalIgnoreCase);
}

public class MaxioSettingsValidator : IValidateOptions<MaxioSettings>
{
    public ValidateOptionsResult Validate(string? name, MaxioSettings o)
    {
        if (string.IsNullOrWhiteSpace(o.ApiKey))
            return ValidateOptionsResult.Fail("Maxio:ApiKey is not configured (set it with dotnet user-secrets or your secret store).");
        var hasBase = !string.IsNullOrWhiteSpace(o.BaseUrl);
        if (!hasBase && string.IsNullOrWhiteSpace(o.Subdomain))
            return ValidateOptionsResult.Fail("Maxio:Subdomain is not configured (set it with dotnet user-secrets or your secret store).");
        var env = o.Environment?.Trim();
        if (!string.IsNullOrEmpty(env)
            && !string.Equals(env, "Us", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(env, "Eu", StringComparison.OrdinalIgnoreCase))
            return ValidateOptionsResult.Fail("Maxio:Environment must be 'Us' or 'Eu'.");
        if (hasBase && !Uri.TryCreate(o.BaseUrl!.Trim(), UriKind.Absolute, out _))
            return ValidateOptionsResult.Fail("Maxio:BaseUrl is not an absolute URL.");
        return ValidateOptionsResult.Success;
    }
}

public static class MaxioServiceCollectionExtensions
{
    public static IServiceCollection AddMaxioBilling(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddSingleton<IValidateOptions<MaxioSettings>, MaxioSettingsValidator>();
        services.AddOptions<MaxioSettings>().Bind(configuration.GetSection(MaxioSettings.SectionName)).ValidateOnStart();

        services.AddMaxioAdvancedBillingClient(options =>
            {
                var s = configuration.GetSection(MaxioSettings.SectionName).Get<MaxioSettings>() ?? new MaxioSettings();
                options.BasicAuth = new BasicAuthCredentials { Username = s.ApiKey!.Trim(), Password = "x" };
                options.Environment = s.IsEu ? ServerEnvironment.Eu : ServerEnvironment.Us;
                if (!string.IsNullOrWhiteSpace(s.Subdomain))
                {
                    options.Server.Production.Us.Site = s.Subdomain.Trim();
                    options.Server.Production.Eu.Site = s.Subdomain.Trim();
                }
                if (!string.IsNullOrWhiteSpace(s.BaseUrl))
                {
                    // verbatim override of the API base address
                    options.Server.Production.Us.BaseUrl = s.BaseUrl;
                    options.Server.Production.Eu.BaseUrl = s.BaseUrl;
                }
                options.Timeout = TimeSpan.FromSeconds(10);
            })
            .ConfigurePrimaryHttpMessageHandler(() => new System.Net.Http.SocketsHttpHandler
            {
                PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            });

        services.AddScoped<MaxioBillingService>();
        return services;
    }
}
