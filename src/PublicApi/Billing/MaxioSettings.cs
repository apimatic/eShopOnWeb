using System;
using System.Net.Http;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Core.Configuration;
using MaxioAdvancedBilling.Servers;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>Bound from the "Maxio:" configuration section.</summary>
public class MaxioSettings
{
    public const string SECTION = "Maxio";

    public string? ApiKey { get; set; }
    public string? Subdomain { get; set; }
    public string? Environment { get; set; }
    /// <summary>Optional. When set it is used verbatim as the API base address.</summary>
    public string? BaseUrl { get; set; }
}

public static class MaxioServiceCollectionExtensions
{
    /// <summary>One shared retries-off options object: every write goes out once.</summary>
    public static readonly RequestOptions WriteOnce = new() { MaxRetries = 0 };

    public static IServiceCollection AddMaxioBilling(this IServiceCollection services, IConfiguration configuration)
    {
        var settings = configuration.GetSection(MaxioSettings.SECTION).Get<MaxioSettings>() ?? new MaxioSettings();

        // Fail fast: a blank part of the credential is as bad as a missing one.
        if (string.IsNullOrWhiteSpace(settings.ApiKey))
            throw new InvalidOperationException("Configuration value 'Maxio:ApiKey' is missing or blank.");
        if (string.IsNullOrWhiteSpace(settings.Subdomain))
            throw new InvalidOperationException("Configuration value 'Maxio:Subdomain' is missing or blank.");
        if (string.IsNullOrWhiteSpace(settings.Environment))
            throw new InvalidOperationException("Configuration value 'Maxio:Environment' is missing or blank.");
        if (!TryParseEnvironment(settings.Environment, out var environment))
            throw new InvalidOperationException("Configuration value 'Maxio:Environment' must be 'Us' or 'Eu'.");
        if (!string.IsNullOrWhiteSpace(settings.BaseUrl) && !Uri.IsWellFormedUriString(settings.BaseUrl, UriKind.Absolute))
            throw new InvalidOperationException("Configuration value 'Maxio:BaseUrl' must be an absolute URL when set.");

        services.AddSingleton(settings);
        services.AddSingleton<BillingTurns>();

        services.AddMaxioAdvancedBillingClient(options =>
            {
                options.BasicAuth = new BasicAuthCredentials { Username = settings.ApiKey!, Password = "x" };
                options.Environment = environment;
                options.Server.Production.Us.Site = settings.Subdomain!;
                options.Server.Production.Eu.Site = settings.Subdomain!;
                if (!string.IsNullOrWhiteSpace(settings.BaseUrl))
                {
                    options.Server.Production.Us.BaseUrl = settings.BaseUrl!;
                    options.Server.Production.Eu.BaseUrl = settings.BaseUrl!;
                }
                options.Timeout = TimeSpan.FromSeconds(15); // per attempt; the whole request is bounded by BillingService
                options.Logging = new LoggingOptions { LogRequestBody = false, LogRequestHeaders = false };
            })
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                PooledConnectionLifetime = TimeSpan.FromMinutes(5)
            });

        return services;
    }

    private static bool TryParseEnvironment(string value, out ServerEnvironment environment)
    {
        switch (value.Trim().ToLowerInvariant())
        {
            case "us": environment = ServerEnvironment.Us; return true;
            case "eu": environment = ServerEnvironment.Eu; return true;
            default: environment = ServerEnvironment.Us; return false;
        }
    }
}
