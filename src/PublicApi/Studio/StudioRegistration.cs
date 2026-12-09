using System;
using System.Net.Http;
using System.Threading.Tasks;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using MindbodyPublicApi;
using MindbodyPublicApi.Core.Configuration;

namespace Microsoft.eShopWeb.PublicApi.Studio;

public static class StudioRegistration
{
    /// <summary>Refuses to start the host when a required <c>Mindbody:</c> key is blank, naming the key (never a value).</summary>
    private sealed class MindbodySettingsValidator : IValidateOptions<MindbodySettings>
    {
        public ValidateOptionsResult Validate(string? name, MindbodySettings options)
        {
            var problems = options.Validate();
            return problems.Length == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(problems);
        }
    }

    public static IServiceCollection AddStudio(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<MindbodySettings>()
            .Bind(configuration.GetSection(MindbodySettings.SECTION))
            .ValidateOnStart();
        services.AddSingleton<IValidateOptions<MindbodySettings>, MindbodySettingsValidator>();

        services.AddMindbodyPublicApiClient(options =>
            {
                var settings = configuration.GetSection(MindbodySettings.SECTION).Get<MindbodySettings>() ?? new MindbodySettings();
                // The key is read on every request, so a rotated key reaches the next call without a restart
                // (when the configuration source reloads).
                options.ApiKeyProvider = _ => ValueTask.FromResult<string?>(configuration[MindbodySettings.SECTION + ":ApiKey"]);
                options.ApiKey = settings.ApiKey;
                if (!string.IsNullOrWhiteSpace(settings.BaseUrl))
                    options.Server.Default.Production.BaseUrl = settings.BaseUrl; // verbatim
                // Reads may be resent by the SDK a couple of times; writes are sent with MaxRetries = 0 per call.
                options.Retry = new RetryOptions { MaxRetries = 2 };
                // Per attempt. The whole request is bounded separately by StudioService.RequestBudget.
                options.Timeout = TimeSpan.FromSeconds(8);
                // Request bodies carry a password and personal data: never logged.
                options.Logging = options.Logging with { LogRequestBody = false };
            })
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                // The client is a singleton that runs for weeks: recycle connections so DNS changes are picked up.
                PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            });

        services.AddSingleton<MindbodyGateway>();
        services.AddSingleton<ClaimStore>();
        services.AddSingleton<StudioSiteContext>();
        services.AddScoped<StudioClientRegistry>();
        services.AddScoped<StudioService>();
        return services;
    }
}
