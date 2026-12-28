using System.Linq;
using System;
using System.ComponentModel.DataAnnotations;
using System.Net.Http;
using System.Threading;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Authentication.Basic;
using MaxioAdvancedBilling.Servers;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

public static class MaxioServiceCollectionExtensions
{
    // Maxio Basic auth: username is the API key, the password is the literal "x" (protocol constant).
    private const string BASIC_AUTH_PASSWORD = "x";

    public static IServiceCollection AddMaxioSubscriptions(this IServiceCollection services, IConfiguration configuration)
    {
        var section = configuration.GetSection(MaxioSettings.CONFIG_NAME);
        services.AddOptions<MaxioSettings>().Bind(section)
            .Validate(s => !s.Validate(new ValidationContext(s)).Any(), "Maxio configuration is incomplete.")
            .ValidateOnStart();

        // Fail fast, naming the missing keys (never values), before the host serves anything.
        var settings = section.Get<MaxioSettings>() ?? new MaxioSettings();
        var problems = settings.Validate(new ValidationContext(settings)).Select(r => r.ErrorMessage).ToList();
        if (problems.Count > 0)
            throw new InvalidOperationException("Invalid Maxio configuration: " + string.Join(" ", problems));

        // Options are captured once when the singleton client is first resolved: key rotation needs a restart.
        services.AddMaxioAdvancedBillingClient(options =>
        {
            options.Environment = ServerEnvironment.Us;
            options.BasicAuth = new BasicAuthCredentials { Username = settings.ApiKey!, Password = BASIC_AUTH_PASSWORD };
            options.Server.Production.Us.Site = settings.Subdomain!;
            if (!string.IsNullOrWhiteSpace(settings.BaseUrl))
                options.Server.Production.Us.BaseUrl = settings.BaseUrl!;
            options.Timeout = TimeSpan.FromSeconds(10); // per attempt; the whole call is bounded in the service
        })
        .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
        {
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        });

        services.AddSingleton<ISubscriptionService, SubscriptionService>();
        return services;
    }
}
