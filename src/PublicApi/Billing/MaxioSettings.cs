using System;
using System.Net.Http;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Core.Configuration;
using Microsoft.eShopWeb.Infrastructure.Billing;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;

namespace Microsoft.eShopWeb.PublicApi.Billing;

internal sealed class MaxioSettings
{
    public string? ApiKey { get; init; }
    public string? Subdomain { get; init; }
    public string? ProductFamilyHandle { get; init; }
    public string? BaseUrl { get; init; }
}

internal static class BillingRegistration
{
    public static void AddSubscriptionBilling(this IServiceCollection services, IConfiguration configuration,
        IHostEnvironment environment)
    {
        services.AddSingleton(_ => Validate(configuration, environment));
        services.AddScoped<SubscriptionBilling>();
        services.AddScoped<BillingWriteClaims>();
        services.AddSingleton<BillingSignupLock>();

        services.AddMaxioAdvancedBillingClient(options =>
        {
            var settings = ReadSettings(configuration);
            if (settings is null)
            {
                return;
            }

            options.BasicAuth = new BasicAuthCredentials { Username = settings.ApiKey!, Password = "x" };
            if (string.IsNullOrEmpty(settings.BaseUrl))
            {
                options.Server.Production.Us.Site = settings.Subdomain!;
            }
            else
            {
                options.Server.Production.Us.BaseUrl = settings.BaseUrl;
            }

            options.Timeout = TimeSpan.FromSeconds(6);
            options.Retry = new RetryOptions { MaxRetries = 1, Delay = TimeSpan.FromMilliseconds(250) };
            options.Logging = new LoggingOptions
            {
                LoggerFactory = NullLoggerFactory.Instance,
                LogRequestBody = false
            };
        })
        .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false })
        .RemoveAllLoggers();
    }

    private static MaxioSettings? ReadSettings(IConfiguration configuration) =>
        configuration.GetSection("Maxio").Get<MaxioSettings>();

    private static MaxioSettings Validate(IConfiguration configuration, IHostEnvironment environment)
    {
        var settings = ReadSettings(configuration);
        if (settings is null)
        {
            return new MaxioSettings();
        }

        Require(settings.ApiKey, "Maxio:ApiKey");
        Require(settings.ProductFamilyHandle, "Maxio:ProductFamilyHandle");
        if (string.IsNullOrEmpty(settings.BaseUrl))
        {
            Require(settings.Subdomain, "Maxio:Subdomain");
            if (Uri.CheckHostName(settings.Subdomain) != UriHostNameType.Dns
                || settings.Subdomain!.Contains('.'))
            {
                throw new InvalidOperationException("Maxio:Subdomain must be a single DNS label.");
            }
        }
        else if (!Uri.TryCreate(settings.BaseUrl, UriKind.Absolute, out var address)
                 || address.Scheme is not ("https" or "http") || address.UserInfo.Length > 0
                 || address.Query.Length > 0 || address.Fragment.Length > 0)
        {
            throw new InvalidOperationException("Maxio:BaseUrl must be an absolute HTTP(S) API base URL.");
        }

        if (!environment.IsDevelopment())
        {
            Require(configuration[IdentityTokenClaimService.SigningKeySetting],
                IdentityTokenClaimService.SigningKeySetting);
        }

        return settings;
    }

    private static void Require(string? value, string setting)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            throw new InvalidOperationException($"{setting} must be configured.");
        }
    }
}
