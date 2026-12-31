using System;
using System.Net.Http;
using System.Text.RegularExpressions;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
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

internal static class BillingConfiguration
{
    public static void AddSubscriptionBilling(this IServiceCollection services, IConfiguration configuration)
    {
        var settings = configuration.GetSection("Maxio").Get<MaxioSettings>() ?? new();
        if (string.IsNullOrWhiteSpace(settings.ApiKey))
            throw new InvalidOperationException("Maxio:ApiKey is required.");
        if (string.IsNullOrWhiteSpace(settings.ProductFamilyHandle))
            throw new InvalidOperationException("Maxio:ProductFamilyHandle is required.");

        if (string.IsNullOrWhiteSpace(settings.BaseUrl))
        {
            if (!Regex.IsMatch(settings.Subdomain, @"\A[a-zA-Z0-9][a-zA-Z0-9-]{0,62}\z"))
                throw new InvalidOperationException("Maxio:Subdomain must be a valid site name.");
        }
        else if (!Uri.TryCreate(settings.BaseUrl, UriKind.Absolute, out var uri) ||
                 uri.Scheme is not ("http" or "https") || uri.UserInfo != "" || uri.Query != "" || uri.Fragment != "")
        {
            throw new InvalidOperationException("Maxio:BaseUrl must be an absolute HTTP(S) base address.");
        }

        services.AddSingleton(settings);
        services.AddMaxioAdvancedBillingClient(options =>
        {
            options.Environment = ServerEnvironment.Us;
            if (string.IsNullOrWhiteSpace(settings.BaseUrl))
                options.Server.Production.Us.Site = settings.Subdomain;
            else
                options.Server.Production.Us.BaseUrl = settings.BaseUrl;

            options.BasicAuth = new BasicAuthCredentials { Username = settings.ApiKey, Password = "x" };
            options.Timeout = TimeSpan.FromSeconds(6);
            options.Retry = options.Retry with { MaxRetries = 1 };
            options.Logging = options.Logging with
            {
                LoggerFactory = NullLoggerFactory.Instance,
                LogRequestBody = false
            };
        })
        .RemoveAllLoggers()
        .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
        {
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            AllowAutoRedirect = false,
            UseCookies = false
        });
        services.AddScoped<MaxioBilling>();
        services.AddScoped<BillingWrites>();
        services.AddScoped<ISubscriptionService, SubscriptionService>();
    }
}
