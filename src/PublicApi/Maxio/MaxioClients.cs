using System;
using System.Net.Http;
using System.Threading;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Core.Configuration;
using MaxioAdvancedBilling.Servers;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>
/// Two long-lived SDK clients over the same settings. Reads may be retried by the SDK; writes never are
/// (the application owns reconciliation of a write whose outcome is unknown).
/// </summary>
public sealed class MaxioClients
{
    public MaxioAdvancedBillingClient Reads { get; }
    public MaxioAdvancedBillingClient Writes { get; }

    public MaxioClients(MaxioSettings settings, ILoggerFactory loggerFactory)
    {
        Reads = Build(settings, loggerFactory, new RetryOptions { MaxRetries = 2 });
        Writes = Build(settings, loggerFactory, RetryOptions.Disabled());
    }

    private static MaxioAdvancedBillingClient Build(MaxioSettings s, ILoggerFactory loggerFactory, RetryOptions retry)
    {
        var useEu = string.Equals(s.Environment, "eu", StringComparison.OrdinalIgnoreCase);
        var options = new MaxioAdvancedBillingClientOptions
        {
            Environment = useEu ? ServerEnvironment.Eu : ServerEnvironment.Us,
            BasicAuth = new BasicAuthCredentials { Username = s.ApiKey!, Password = "x" },
            Timeout = TimeSpan.FromSeconds(10),   // per attempt; the whole-call budget is enforced in BillingService
            Retry = retry,
            Logging = new LoggingOptions { LoggerFactory = loggerFactory, LogRequestBody = false },
        };
        options.Server.Production.Us.Site = s.Subdomain!;
        options.Server.Production.Eu.Site = s.Subdomain!;
        if (!string.IsNullOrWhiteSpace(s.BaseUrl))
        {
            options.Server.Production.Us.BaseUrl = s.BaseUrl;
            options.Server.Production.Eu.BaseUrl = s.BaseUrl;
        }

        var handler = new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromMinutes(5) };
        var http = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
        return new MaxioAdvancedBillingClient(http, options);
    }
}

public static class MaxioServiceCollectionExtensions
{
    /// <summary>Binds 'Maxio:' and refuses to start when a required key is missing/blank.</summary>
    public static IServiceCollection AddMaxioBilling(this IServiceCollection services, IConfiguration configuration)
    {
        var settings = configuration.GetSection(MaxioSettings.SectionName).Get<MaxioSettings>() ?? new MaxioSettings();

        var missing = new System.Collections.Generic.List<string>();
        if (string.IsNullOrWhiteSpace(settings.ApiKey)) missing.Add("Maxio:ApiKey");
        if (string.IsNullOrWhiteSpace(settings.Subdomain)) missing.Add("Maxio:Subdomain");
        if (string.IsNullOrWhiteSpace(settings.Environment)) missing.Add("Maxio:Environment");
        if (missing.Count > 0)
            throw new InvalidOperationException(
                $"Maxio is not configured: {string.Join(", ", missing)} must be set (user-secrets or environment).");
        if (!string.Equals(settings.Environment, "us", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(settings.Environment, "eu", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Maxio:Environment must be 'us' or 'eu'.");
        if (!string.IsNullOrWhiteSpace(settings.BaseUrl) &&
            !(Uri.TryCreate(settings.BaseUrl, UriKind.Absolute, out var u) && (u.Scheme == "http" || u.Scheme == "https")))
            throw new InvalidOperationException("Maxio:BaseUrl must be an absolute http(s) URL when set.");

        services.AddSingleton(settings);
        services.AddSingleton<MaxioClients>();
        services.AddSingleton<BillingClaims>();
        services.AddScoped<BillingService>();
        return services;
    }
}
