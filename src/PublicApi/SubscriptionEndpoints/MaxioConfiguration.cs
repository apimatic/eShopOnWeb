using System;
using System.Net.Http;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Core.Configuration;
using MaxioAdvancedBilling.Servers;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

internal sealed class MaxioSettings
{
    public string ApiKey { get; init; } = "";
    public string Subdomain { get; init; } = "";
    public string ProductFamilyHandle { get; init; } = "";
    public string? BaseUrl { get; init; }
}

internal static class MaxioConfiguration
{
    public static bool AddSubscriptionBilling(this IServiceCollection services, IConfiguration configuration, bool development)
    {
        var section = configuration.GetSection("Maxio");
        if (!section.Exists()) return false;

        var settings = section.Get<MaxioSettings>()!;
        Require(settings.ApiKey, "ApiKey");
        Require(settings.Subdomain, "Subdomain");
        Require(settings.ProductFamilyHandle, "ProductFamilyHandle");
        if (Uri.CheckHostName(settings.Subdomain) != UriHostNameType.Dns || settings.Subdomain.Contains('.'))
            throw new InvalidOperationException("Maxio:Subdomain must be a single DNS label.");
        if (settings.BaseUrl is not null &&
            (!Uri.TryCreate(settings.BaseUrl, UriKind.Absolute, out var uri) ||
             (uri.Scheme != Uri.UriSchemeHttps && !(development && uri.IsLoopback && uri.Scheme == Uri.UriSchemeHttp)) ||
             uri.UserInfo.Length != 0 || uri.Query.Length != 0 || uri.Fragment.Length != 0))
            throw new InvalidOperationException("Maxio:BaseUrl must be an absolute HTTPS URL without credentials, query or fragment.");

        var environment = configuration["MAXIO_ENVIRONMENT"];
        var sandbox = development || configuration.GetValue<bool>("UseOnlyInMemoryDatabase") ||
            string.Equals(environment, "sandbox", StringComparison.OrdinalIgnoreCase);
        var eu = string.Equals(environment, "eu", StringComparison.OrdinalIgnoreCase);
        services.AddSingleton(settings);
        services.AddSingleton(sp => new MaxioBillingGateway(sp.GetRequiredService<MaxioAdvancedBillingClient>(), settings,
            sandbox, sp.GetRequiredService<Microsoft.Extensions.Logging.ILogger<MaxioBillingGateway>>()));
        services.AddMaxioAdvancedBillingClient(options =>
        {
            options.BasicAuth = new BasicAuthCredentials { Username = settings.ApiKey, Password = "x" };
            options.Environment = eu ? ServerEnvironment.Eu : ServerEnvironment.Us;
            if (eu)
            {
                options.Server.Production.Eu.Site = settings.Subdomain;
                if (settings.BaseUrl is not null) options.Server.Production.Eu.BaseUrl = settings.BaseUrl;
            }
            else
            {
                options.Server.Production.Us.Site = settings.Subdomain;
                if (settings.BaseUrl is not null) options.Server.Production.Us.BaseUrl = settings.BaseUrl;
            }
            options.Timeout = TimeSpan.FromSeconds(4);
            options.Retry = new RetryOptions { MaxRetries = 1, Delay = TimeSpan.FromMilliseconds(200) };
            // Customer lookups contain identifiers. Use application diagnostics rather than SDK or transport URLs.
            options.Logging = new LoggingOptions { LoggerFactory = NullLoggerFactory.Instance, LogRequestBody = false };
        })
        .RemoveAllLoggers()
        .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            PooledConnectionLifetime = TimeSpan.FromMinutes(5)
        });
        services.AddSingleton<BillingClaimStore>();
        services.AddScoped<SubscriptionBilling>();
        services.AddHostedService<BillingReconciliationWorker>();
        return true;
    }

    private static void Require(string value, string key)
    {
        if (string.IsNullOrWhiteSpace(value))
            throw new InvalidOperationException($"Maxio:{key} is required when subscription billing is configured.");
    }
}
