using System;
using System.Collections.Generic;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Core.Configuration;
using MaxioAdvancedBilling.Servers;

namespace Microsoft.eShopWeb.PublicApi.BillingEndpoints;

/// <summary>The "Maxio:" configuration section. No value is ever hard-coded.</summary>
public class MaxioSettings
{
    public const string SectionName = "Maxio";

    public string? ApiKey { get; set; }
    public string? Subdomain { get; set; }
    public string? Environment { get; set; }
    /// <summary>Optional. When set it is used verbatim as the API base address.</summary>
    public string? BaseUrl { get; set; }

    public ServerEnvironment ParseEnvironment() =>
        string.Equals(Environment?.Trim(), "EU", StringComparison.OrdinalIgnoreCase) ? ServerEnvironment.Eu : ServerEnvironment.Us;
}

internal sealed class MaxioSettingsValidator : IValidateOptions<MaxioSettings>
{
    public ValidateOptionsResult Validate(string? name, MaxioSettings o)
    {
        var failures = new List<string>();
        if (string.IsNullOrWhiteSpace(o.ApiKey)) failures.Add("Maxio:ApiKey is not configured (set it with dotnet user-secrets or your secret store).");
        if (string.IsNullOrWhiteSpace(o.Subdomain)) failures.Add("Maxio:Subdomain is not configured.");
        var env = o.Environment?.Trim();
        if (!string.Equals(env, "US", StringComparison.OrdinalIgnoreCase) && !string.Equals(env, "EU", StringComparison.OrdinalIgnoreCase))
            failures.Add("Maxio:Environment must be US or EU.");
        if (o.BaseUrl is not null && (string.IsNullOrWhiteSpace(o.BaseUrl) || !Uri.TryCreate(o.BaseUrl, UriKind.Absolute, out _)))
            failures.Add("Maxio:BaseUrl, when set, must be an absolute URL.");
        return failures.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(failures);
    }
}

public static class MaxioSetup
{
    public static IServiceCollection AddMaxioBilling(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<MaxioSettings>().Bind(configuration.GetSection(MaxioSettings.SectionName)).ValidateOnStart();
        services.AddSingleton<IValidateOptions<MaxioSettings>, MaxioSettingsValidator>();

        services.AddMaxioAdvancedBillingClient(options =>
            {
                var s = configuration.GetSection(MaxioSettings.SectionName).Get<MaxioSettings>() ?? new MaxioSettings();
                options.BasicAuth = new BasicAuthCredentials { Username = s.ApiKey!, Password = "x" };
                options.Environment = s.ParseEnvironment();
                options.Server.Production.Us.Site = s.Subdomain!;
                options.Server.Production.Eu.Site = s.Subdomain!;
                if (!string.IsNullOrWhiteSpace(s.BaseUrl))
                {
                    options.Server.Production.Us.BaseUrl = s.BaseUrl;
                    options.Server.Production.Eu.BaseUrl = s.BaseUrl;
                }
                options.Timeout = TimeSpan.FromSeconds(15);   // per attempt; the whole call is bounded by BillingService
                options.Retry = new RetryOptions { MaxRetries = 2 };
                options.Logging = options.Logging with { LogRequestBody = false };
            })
            .ConfigurePrimaryHttpMessageHandler(() => new System.Net.Http.SocketsHttpHandler
            {
                PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            });

        services.AddScoped<BillingService>();
        return services;
    }
}
