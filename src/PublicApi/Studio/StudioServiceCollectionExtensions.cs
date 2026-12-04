using System;
using System.Threading.Tasks;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using MindbodyPublicApi;
using MindbodyPublicApi.Core.Configuration;
using MindbodyPublicApi.Servers;

namespace Microsoft.eShopWeb.PublicApi.Studio;

public static class StudioServiceCollectionExtensions
{
    public static IServiceCollection AddStudio(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddSingleton<IValidateOptions<MindbodySettings>, MindbodySettingsValidator>();
        services.AddOptions<MindbodySettings>()
            .Bind(configuration.GetSection(MindbodySettings.SectionName))
            .ValidateOnStart(); // the host refuses to start when a setting is missing or blank

        services.AddSingleton(TimeProvider.System);

        services.AddMindbodyPublicApiClient(options =>
        {
            // The API key is read live on every request, so a rotated key needs no restart.
            options.ApiKeyProvider = ct => new ValueTask<string?>(configuration[$"{MindbodySettings.SectionName}:{nameof(MindbodySettings.ApiKey)}"]);
            options.Timeout = TimeSpan.FromSeconds(6);           // per attempt; the whole-call budget is enforced by MindbodyGateway
            options.Retry = new RetryOptions { MaxRetries = 2 }; // reads only: every write passes MaxRetries = 0
            options.Logging = new LoggingOptions
            {
                LogRequestBody = false, // bodies carry personal data and the staff password
                LogRequestHeaders = false,
                LogResponseHeaders = false,
                RedactedKeys = ["sig", "signature", "access_token", "apikey", "api_key", "client_secret", "password",
                    "refresh_token", "code", "assertion", "client_assertion", "username", "birthdate", "mobilephone", "email", "addressline1", "postalcode"],
            };
            // Mindbody:BaseUrl, when set, replaces the public address verbatim. It is read when the client is built.
            var baseUrl = configuration[$"{MindbodySettings.SectionName}:{nameof(MindbodySettings.BaseUrl)}"];
            if (!string.IsNullOrWhiteSpace(baseUrl))
                options.Server.Default.Production.BaseUrl = baseUrl;
        }).ConfigurePrimaryHttpMessageHandler(() => new System.Net.Http.SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromMinutes(5) });

        services.AddSingleton<StudioStore>();
        services.AddSingleton<StaffTokenProvider>();
        services.AddSingleton<MindbodyGateway>();
        services.AddSingleton<SiteClock>();
        services.AddSingleton<StudioReadService>();
        services.AddSingleton<StudioClientService>();
        services.AddSingleton<StudioBookingService>();
        return services;
    }
}
