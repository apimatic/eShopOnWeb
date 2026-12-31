using System;
using System.Linq;
using System.Net.Http;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Core.Configuration;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

internal sealed class MaxioSettings
{
    public string? ApiKey { get; set; }
    public string? Subdomain { get; set; }
    public string? ProductFamilyHandle { get; set; }
    public string? BaseUrl { get; set; }

    public bool IsConfigured => ApiKey is not null || Subdomain is not null ||
        ProductFamilyHandle is not null || BaseUrl is not null;

    public string Destination => BaseUrl ?? Subdomain ?? string.Empty;

    public bool HasValidDestination() => BaseUrl is not null
        ? Uri.TryCreate(BaseUrl, UriKind.Absolute, out var uri) &&
            (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp) &&
            uri.UserInfo.Length == 0 && uri.Query.Length == 0 && uri.Fragment.Length == 0
        : !string.IsNullOrWhiteSpace(Subdomain) && Subdomain.Length <= 63 &&
            char.IsAsciiLetterOrDigit(Subdomain[0]) && char.IsAsciiLetterOrDigit(Subdomain[^1]) &&
            Subdomain.All(c => char.IsAsciiLetterOrDigit(c) || c == '-');
}

internal static class MaxioConfiguration
{
    public static void AddSubscriptionBilling(this IServiceCollection services, IConfiguration configuration,
        IHostEnvironment environment)
    {
        var section = configuration.GetSection("Maxio");
        services.AddOptions<MaxioSettings>()
            .Bind(section)
            .Validate(s => !s.IsConfigured || !string.IsNullOrWhiteSpace(s.ApiKey), "Maxio:ApiKey is required.")
            .Validate(s => !s.IsConfigured || !string.IsNullOrWhiteSpace(s.ProductFamilyHandle),
                "Maxio:ProductFamilyHandle is required.")
            .Validate(s => !s.IsConfigured || s.HasValidDestination(),
                "Configure Maxio:Subdomain or a valid HTTP(S) Maxio:BaseUrl.")
            .Validate(s => !s.IsConfigured || environment.IsDevelopment() || JwtSigningKey.IsConfigured(configuration),
                $"{JwtSigningKey.ConfigurationKey} is required for subscription billing outside Development.")
            .ValidateOnStart();

        services.AddMaxioAdvancedBillingClient(options =>
        {
            var settings = section.Get<MaxioSettings>() ?? new MaxioSettings();
            if (settings.IsConfigured)
            {
                options.BasicAuth = new BasicAuthCredentials { Username = settings.ApiKey!, Password = "x" };
                if (settings.BaseUrl is not null)
                {
                    options.Server.Production.Us.BaseUrl = settings.BaseUrl;
                }
                else
                {
                    options.Server.Production.Us.Site = settings.Subdomain!;
                }
            }

            options.Timeout = TimeSpan.FromSeconds(5);
            options.Retry = new RetryOptions { MaxRetries = 1 };
            options.Logging = new LoggingOptions
            {
                LoggerFactory = NullLoggerFactory.Instance,
                LogRequestBody = false
            };
        })
        .RemoveAllLoggers()
        .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            PooledConnectionLifetime = TimeSpan.FromMinutes(5)
        });

        services.AddScoped<BillingWriteStore>();
        services.AddScoped<SubscriptionBilling>();
    }
}
