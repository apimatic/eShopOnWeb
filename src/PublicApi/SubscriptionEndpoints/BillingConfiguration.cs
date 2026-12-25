using System;
using System.Net.Http;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Core.Configuration;
using MaxioAdvancedBilling.Servers;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

internal sealed class BillingConfiguration
{
    public string ApiKey { get; init; } = "";
    public string Subdomain { get; init; } = "";
    public string ProductFamilyHandle { get; init; } = "";
    public string? BaseUrl { get; init; }

    public static bool AddBilling(IServiceCollection services, IConfiguration configuration, bool sandboxOnly)
    {
        var section = configuration.GetSection("Maxio");
        if (!section.Exists()) return false; // One-time commerce does not require a billing provider.
        var settings = section.Get<BillingConfiguration>() ?? new BillingConfiguration();
        if (string.IsNullOrWhiteSpace(settings.ApiKey))
            throw new InvalidOperationException("Maxio:ApiKey is required.");
        if (string.IsNullOrWhiteSpace(settings.Subdomain) || settings.Subdomain.Length > 63 ||
            !System.Text.RegularExpressions.Regex.IsMatch(settings.Subdomain, @"\A[A-Za-z0-9](?:[A-Za-z0-9-]*[A-Za-z0-9])?\z"))
            throw new InvalidOperationException("Maxio:Subdomain must be a valid bare site subdomain.");
        if (string.IsNullOrWhiteSpace(settings.ProductFamilyHandle))
            throw new InvalidOperationException("Maxio:ProductFamilyHandle is required.");
        if (settings.BaseUrl is not null && (!Uri.TryCreate(settings.BaseUrl, UriKind.Absolute, out var url) ||
            (url.Scheme != Uri.UriSchemeHttps && !(sandboxOnly && url.IsLoopback && url.Scheme == Uri.UriSchemeHttp)) ||
            url.UserInfo.Length != 0 || url.Query.Length != 0 || url.Fragment.Length != 0 ||
            settings.BaseUrl.Contains('{') || settings.BaseUrl.Contains('}')))
            throw new InvalidOperationException("Maxio:BaseUrl must be an absolute HTTPS URL (HTTP loopback is allowed in development), without credentials, templates, a query or a fragment.");

        services.AddSingleton(settings);
        services.AddScoped<BillingClaimStore>();
        services.AddScoped<MaxioBillingGateway>();
        services.AddScoped<SubscriptionBilling>();
        services.AddMaxioAdvancedBillingClient(options =>
        {
            options.Environment = ServerEnvironment.Us;
            options.Server.Production.Us.Site = settings.Subdomain;
            if (settings.BaseUrl is not null) options.Server.Production.Us.BaseUrl = settings.BaseUrl;
            options.BasicAuth = new BasicAuthCredentials { Username = settings.ApiKey, Password = "x" };
            options.Timeout = TimeSpan.FromSeconds(4);
            options.Retry = new RetryOptions { MaxRetries = 1, Delay = TimeSpan.FromMilliseconds(200) };
            options.Logging = new LoggingOptions { LoggerFactory = NullLoggerFactory.Instance, LogRequestBody = false };
        }).ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            PooledConnectionLifetime = TimeSpan.FromMinutes(5)
        }).RemoveAllLoggers();
        return true;
    }
}
