using System;
using System.Net.Http;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Core.Configuration;
using MaxioAdvancedBilling.Servers;
using Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionBilling;

internal static class BillingRegistration
{
    public static void AddSubscriptionBilling(this IServiceCollection services, IConfiguration configuration)
    {
        var section = configuration.GetSection(MaxioSettings.SectionName);
        var options = services.AddOptions<MaxioSettings>().Bind(section);
        if (section.Exists())
        {
            options
                .Validate(settings => !string.IsNullOrWhiteSpace(settings.ApiKey), "Maxio:ApiKey is required.")
                .Validate(settings => !string.IsNullOrEmpty(settings.BaseUrl) || settings.HasValidSubdomain(),
                    "Maxio:Subdomain must be a site subdomain when Maxio:BaseUrl is absent.")
                .Validate(settings => !string.IsNullOrWhiteSpace(settings.ProductFamilyHandle),
                    "Maxio:ProductFamilyHandle is required.")
                .Validate(settings => settings.HasValidBaseUrl(), "Maxio:BaseUrl must be an absolute HTTP or HTTPS URL.")
                .ValidateOnStart();
        }

        services.AddMaxioAdvancedBillingClient(client =>
        {
            client.Environment = ServerEnvironment.Us;
            client.Timeout = TimeSpan.FromSeconds(4);
            client.Retry = new RetryOptions { MaxRetries = 1, Delay = TimeSpan.FromMilliseconds(250) };
            client.Logging = new LoggingOptions { LoggerFactory = NullLoggerFactory.Instance };

            var settings = section.Get<MaxioSettings>();
            if (settings?.ApiKey is null)
            {
                return;
            }

            client.BasicAuth = new BasicAuthCredentials { Username = settings.ApiKey, Password = "x" };
            var server = client.Server.Production.Us;
            if (!string.IsNullOrEmpty(settings.BaseUrl))
            {
                server.BaseUrl = settings.BaseUrl;
            }
            else
            {
                server.Site = settings.Subdomain!;
            }
        })
        .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
        {
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            AllowAutoRedirect = false,
            UseCookies = false
        })
        .RemoveAllLoggers();

        services.AddScoped<BillingWriteClaims>();
        services.AddScoped<ISubscriptionBillingService, SubscriptionBillingService>();
        services.AddScoped<BillingExceptionFilter>();
    }
}
