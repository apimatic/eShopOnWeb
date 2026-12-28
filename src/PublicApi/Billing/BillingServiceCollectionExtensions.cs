using System;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Core.Configuration;
using MaxioAdvancedBilling.Models.Enums;
using MaxioAdvancedBilling.Servers;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public static class BillingServiceCollectionExtensions
{
    public static IServiceCollection AddMaxioBilling(this IServiceCollection services, IConfiguration configuration)
    {
        var section = configuration.GetSection(MaxioSettings.SectionName);

        services.AddOptions<MaxioSettings>()
            .Bind(section)
            .ValidateDataAnnotations()
            .Validate(s => CollectionMethod.TryGetKnownValue(s.PaymentCollectionMethod, out _),
                "Maxio:PaymentCollectionMethod is not a known collection method.")
            .Validate(s => string.IsNullOrWhiteSpace(s.BaseUrl) || Uri.TryCreate(s.BaseUrl, UriKind.Absolute, out _),
                "Maxio:BaseUrl must be an absolute URL when set.")
            .ValidateOnStart(); // host refuses to start when Maxio:ApiKey / Subdomain / ProductFamilyHandle is missing

        // Settings are read once, when the client is first resolved; a rotated key needs a restart.
        services.AddMaxioAdvancedBillingClient(options =>
        {
            var s = section.Get<MaxioSettings>() ?? new MaxioSettings();
            options.Environment = ServerEnvironment.Us;
            options.Timeout = s.AttemptTimeout;
            options.BasicAuth = new BasicAuthCredentials { Username = s.ApiKey ?? string.Empty, Password = "x" };
            options.Server.Production.Us.Site = s.Subdomain ?? string.Empty;
            if (!string.IsNullOrWhiteSpace(s.BaseUrl))
                options.Server.Production.Us.BaseUrl = s.BaseUrl; // verbatim override
            // Request bodies carry customer personal data: never log them.
            options.Logging = options.Logging with { LogRequestBody = false };
        });

        services.AddSingleton<Converge>();
        services.AddScoped<ISubscriptionService, SubscriptionService>();
        return services;
    }
}
