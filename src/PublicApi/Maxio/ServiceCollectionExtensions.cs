using System;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Core.Configuration;
using MaxioAdvancedBilling.Servers;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

public static class MaxioServiceCollectionExtensions
{
    /// <summary>Binds Maxio:* (failing startup when unusable) and registers the SDK client and billing services.</summary>
    public static IServiceCollection AddMaxioBilling(this IServiceCollection services, IConfiguration configuration)
    {
        var settings = configuration.GetSection(MaxioSettings.SECTION).Get<MaxioSettings>() ?? new MaxioSettings();
        settings.Validate(); // refuse to start on missing/blank/invalid settings

        services.AddSingleton(settings);

        services.AddMaxioAdvancedBillingClient(options =>
        {
            options.BasicAuth = new BasicAuthCredentials { Username = settings.ApiKey!.Trim(), Password = "x" };
            options.Timeout = TimeSpan.FromSeconds(15); // per attempt; whole-call budget is enforced in MaxioGateway
            options.Retry = new RetryOptions { MaxRetries = 2 };
            options.Logging = new LoggingOptions { LogRequestBody = false };
            var eu = settings.IsEu;
            options.Environment = eu ? ServerEnvironment.Eu : ServerEnvironment.Us;
            if (eu)
            {
                options.Server.Production.Eu.Site = settings.Subdomain!.Trim();
                if (!string.IsNullOrWhiteSpace(settings.BaseUrl)) options.Server.Production.Eu.BaseUrl = settings.BaseUrl;
            }
            else
            {
                options.Server.Production.Us.Site = settings.Subdomain!.Trim();
                if (!string.IsNullOrWhiteSpace(settings.BaseUrl)) options.Server.Production.Us.BaseUrl = settings.BaseUrl;
            }
        });

        services.AddSingleton<Converge>();
        services.AddSingleton<MaxioGateway>();
        services.AddScoped<BillingService>();
        return services;
    }
}
