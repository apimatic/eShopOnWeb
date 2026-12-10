using System;
using System.Linq;
using System.Net.Http;
using System.Threading.Tasks;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using MindbodyPublicApi;
using MindbodyPublicApi.Core.Configuration;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

public static class StudioServiceCollectionExtensions
{
    /// <summary>Registers the Mindbody client and the studio services. The host refuses to start without the <c>Mindbody:</c> settings.</summary>
    public static IServiceCollection AddStudio(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddSingleton<IValidateOptions<MindbodySettings>, MindbodySettingsValidator>();
        services.AddOptions<MindbodySettings>()
            .Bind(configuration.GetSection(MindbodySettings.SectionName))
            .ValidateOnStart();

        services.TryAddSingleton(TimeProvider.System);

        services.AddMindbodyPublicApiClient(options =>
            {
                // Built once, when the client is first resolved. The API key is read again on every request,
                // so a rotated key applies without a restart; the other values need a restart.
                var settings = configuration.GetSection(MindbodySettings.SectionName).Get<MindbodySettings>() ?? new MindbodySettings();

                options.ApiKeyProvider = _ =>
                    new ValueTask<string?>(configuration[$"{MindbodySettings.SectionName}:{nameof(MindbodySettings.ApiKey)}"]);

                if (!string.IsNullOrWhiteSpace(settings.BaseUrl))
                    options.Server.Default.Production.BaseUrl = settings.BaseUrl;

                options.Timeout = TimeSpan.FromSeconds(6); // per attempt; the request deadline bounds the whole call
                options.Retry = new RetryOptions { MaxRetries = 1 };

                // Request bodies carry address, birth date, phone and the staff password: never log them.
                options.Logging = options.Logging with
                {
                    LogRequestBody = false,
                    LogRequestHeaders = false,
                    LogResponseHeaders = false,
                    RedactedHeaders = options.Logging.RedactedHeaders.Append("Authorization").ToArray(),
                    RedactedKeys = options.Logging.RedactedKeys
                        .Concat(new[] { "Username", "AccessToken", "BirthDate", "MobilePhone", "AddressLine1", "PostalCode", "Email" })
                        .ToArray(),
                };
            })
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            });

        services.AddSingleton<StaffTokenProvider>();
        services.AddSingleton<StudioGateway>();
        services.AddScoped<StudioService>();
        return services;
    }
}
