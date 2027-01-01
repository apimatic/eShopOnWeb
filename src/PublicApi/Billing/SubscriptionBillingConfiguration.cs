using System;
using System.Net.Http;
using Microsoft.eShopWeb.ApplicationCore.Constants;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Microsoft.eShopWeb.PublicApi.Billing;

internal static class SubscriptionBillingConfiguration
{
    public static void AddSubscriptionBilling(
        this IServiceCollection services, IConfiguration configuration, IHostEnvironment environment)
    {
        var section = configuration.GetSection(MaxioOptions.SectionName);
        if (section.Exists() && !environment.IsDevelopment())
        {
            var key = IdentityTokenClaimService.GetSigningKey(configuration);
            if (key.KeySize < 256 ||
                configuration[IdentityTokenClaimService.SigningKeyConfiguration] is null or AuthorizationConstants.JWT_SECRET_KEY)
            {
                throw new InvalidOperationException("Configure a deployment-specific Jwt:SigningKey of at least 32 bytes to enable subscription billing.");
            }
        }

        services.Configure<MaxioOptions>(section);
        services.AddHttpClient<MaxioClient>(client => client.Timeout = TimeSpan.FromSeconds(15))
            .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false })
            .RedactLoggedHeaders(new[] { "Authorization" });
        services.AddScoped<SubscriptionEnrollmentReservations>();
        services.AddScoped<SubscriptionBillingService>();
    }
}
