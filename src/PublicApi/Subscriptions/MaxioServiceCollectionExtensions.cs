using System;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Core.Configuration;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public static class MaxioServiceCollectionExtensions
{
    public static IServiceCollection AddMaxioSubscriptions(this IServiceCollection services, IConfiguration configuration)
    {
        var section = configuration.GetSection(MaxioSettings.CONFIG_NAME);
        services.AddOptions<MaxioSettings>().Bind(section).ValidateOnStart();
        services.AddSingleton<IValidateOptions<MaxioSettings>, MaxioSettingsValidator>();

        // Fail fast at startup (also covers the validator above for hosts that build the client eagerly).
        var settings = section.Get<MaxioSettings>() ?? new MaxioSettings();
        var check = new MaxioSettingsValidator().Validate(null, settings);
        if (check.Failed) throw new InvalidOperationException(string.Join(" ", check.Failures!));

        // The options are read once, when the client is first resolved; a rotated key needs a restart.
        services.AddMaxioAdvancedBillingClient(options =>
        {
            options.BasicAuth = new BasicAuthCredentials { Username = settings.ApiKey!.Trim(), Password = "x" };
            options.Server.Production.Us.Site = settings.Subdomain!.Trim();
            if (!string.IsNullOrWhiteSpace(settings.BaseUrl))
                options.Server.Production.Us.BaseUrl = settings.BaseUrl.Trim();
            options.Timeout = TimeSpan.FromSeconds(settings.AttemptTimeoutSeconds);
            // Logging.LogRequestBody stays at its default (off): request bodies carry customer personal data.
        }).ConfigurePrimaryHttpMessageHandler(() => new System.Net.Http.SocketsHttpHandler
        {
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        });

        services.AddSingleton<StripedTurns>();
        services.AddScoped<ISubscriptionService, SubscriptionService>();
        return services;
    }
}
