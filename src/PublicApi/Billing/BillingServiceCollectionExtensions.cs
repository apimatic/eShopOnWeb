using System;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Servers;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public static class BillingServiceCollectionExtensions
{
    /// <summary>Binds <c>Maxio:</c>, refuses to start when it is incomplete, and registers the SDK client and billing services.</summary>
    public static IServiceCollection AddBilling(this IServiceCollection services, IConfiguration configuration)
    {
        var settings = configuration.GetSection(MaxioSettings.SectionName).Get<MaxioSettings>() ?? new MaxioSettings();
        settings.Validate();

        services.AddMaxioAdvancedBillingClient(options =>
        {
            options.Timeout = TimeSpan.FromSeconds(30); // per attempt; the request budget is enforced in BillingService
            options.BasicAuth = new BasicAuthCredentials { Username = settings.ApiKey!.Trim(), Password = "x" };
            var us = settings.IsUs;
            options.Environment = us ? ServerEnvironment.Us : ServerEnvironment.Eu;
            if (us) options.Server.Production.Us.Site = settings.Subdomain!.Trim();
            else options.Server.Production.Eu.Site = settings.Subdomain!.Trim();
            if (!string.IsNullOrWhiteSpace(settings.BaseUrl))
            {
                // Optional override: used verbatim as the API base address.
                if (us) options.Server.Production.Us.BaseUrl = settings.BaseUrl;
                else options.Server.Production.Eu.BaseUrl = settings.BaseUrl;
            }
        });

        services.AddSingleton<Converge>();
        services.AddSingleton<MaxioCaller>();
        services.AddScoped<BillingService>();
        return services;
    }
}
