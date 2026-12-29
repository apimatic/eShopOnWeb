using System;
using System.Net.Http;
using System.Text;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Core.Configuration;
using MaxioAdvancedBilling.Servers;
using Microsoft.eShopWeb.ApplicationCore.Constants;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

internal static class MaxioBillingConfiguration
{
    public static void AddSubscriptionBilling(this IServiceCollection services, IConfiguration config, IHostEnvironment environment)
    {
        var section = config.GetSection("Maxio");
        var settings = section.Get<MaxioSettings>() ?? new MaxioSettings();
        if (section.Exists())
        {
            if (string.IsNullOrWhiteSpace(settings.ApiKey) ||
                string.IsNullOrWhiteSpace(settings.Subdomain) ||
                string.IsNullOrWhiteSpace(settings.ProductFamilyHandle))
            {
                throw new InvalidOperationException("Configure Maxio:ApiKey, Maxio:Subdomain and Maxio:ProductFamilyHandle together.");
            }

            if (settings.BaseUrl is { Length: > 0 } &&
                (!Uri.TryCreate(settings.BaseUrl, UriKind.Absolute, out var uri) ||
                 (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp) ||
                 uri.UserInfo.Length != 0 || uri.Query.Length != 0 || uri.Fragment.Length != 0))
            {
                throw new InvalidOperationException("Maxio:BaseUrl must be an absolute HTTP(S) API base URL.");
            }

            var key = config["Authentication:JwtSigningKey"];
            if (!environment.IsDevelopment() && (string.IsNullOrWhiteSpace(key) ||
                Encoding.UTF8.GetByteCount(key) < 32 || key == AuthorizationConstants.JWT_SECRET_KEY))
            {
                throw new InvalidOperationException("Configure a private Authentication:JwtSigningKey of at least 32 bytes before enabling billing outside Development.");
            }
        }

        services.AddSingleton(settings);
        services.AddScoped<BillingWriteClaims>();
        services.AddScoped<SubscriptionBilling>();
        services.AddMaxioAdvancedBillingClient(options =>
        {
            options.Environment = ServerEnvironment.Us;
            options.Server.Production.Us.Site = settings.Subdomain;
            if (!string.IsNullOrEmpty(settings.BaseUrl))
            {
                options.Server.Production.Us.BaseUrl = settings.BaseUrl;
            }

            if (settings.Enabled)
            {
                options.BasicAuth = new BasicAuthCredentials { Username = settings.ApiKey, Password = "x" };
            }
            options.Timeout = TimeSpan.FromSeconds(4);
            options.Retry = new RetryOptions { MaxRetries = 1 };
            // The SDK's DI registration assigns the host logger factory.
            options.Logging = options.Logging with { LogRequestBody = false };
        })
        .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            PooledConnectionLifetime = TimeSpan.FromMinutes(5)
        })
        .RemoveAllLoggers();
    }
}

public sealed class MaxioSettings
{
    public string ApiKey { get; init; } = "";
    public string Subdomain { get; init; } = "";
    public string ProductFamilyHandle { get; init; } = "";
    public string? BaseUrl { get; init; }

    internal bool Enabled => !string.IsNullOrWhiteSpace(ApiKey);
    internal string Target => string.IsNullOrEmpty(BaseUrl)
        ? $"https://{Subdomain.ToLowerInvariant()}.chargify.com"
        : new Uri(BaseUrl).AbsoluteUri.TrimEnd('/');
}
