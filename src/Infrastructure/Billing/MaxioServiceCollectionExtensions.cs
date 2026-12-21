using System;
using Microsoft.eShopWeb.Infrastructure.Billing.Maxio;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.Infrastructure.Billing;

/// <summary>
/// Registers the Maxio Advanced Billing integration. Opt-in per host: call this from
/// the composition root of any application that exposes the subscription capability.
/// </summary>
public static class MaxioServiceCollectionExtensions
{
    /// <summary>
    /// Binds <see cref="MaxioOptions"/> from the "Maxio" configuration section, registers
    /// the validating options, the <see cref="IMaxioClient"/> HTTP client and the
    /// <see cref="ISubscriptionBillingService"/>.
    /// </summary>
    /// <remarks>
    /// Validation runs when the options are first resolved (i.e. on the first billing
    /// call), so hosts start up cleanly even when Maxio is not configured; the rest of
    /// the application is unaffected.
    /// </remarks>
    public static IServiceCollection AddMaxioBilling(this IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);

        services.AddOptions<MaxioOptions>()
            .Bind(configuration.GetSection(MaxioOptions.SectionName));

        services.AddSingleton<IValidateOptions<MaxioOptions>, MaxioOptionsValidator>();

        services.AddHttpClient<IMaxioClient, MaxioClient>((serviceProvider, client) =>
        {
            var options = serviceProvider.GetRequiredService<IOptions<MaxioOptions>>().Value;
            client.BaseAddress = options.ResolveBaseAddress();
            client.Timeout = TimeSpan.FromSeconds(30);
        });

        services.AddScoped<ISubscriptionBillingService, SubscriptionBillingService>();

        return services;
    }
}