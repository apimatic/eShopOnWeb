using System;
using System.ComponentModel.DataAnnotations;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Servers;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>Bound from the "Maxio" configuration section.</summary>
public class MaxioSettings
{
    public const string SectionName = "Maxio";

    [Required(AllowEmptyStrings = false)]
    public string? ApiKey { get; set; }

    [Required(AllowEmptyStrings = false)]
    public string? Subdomain { get; set; }

    [Required(AllowEmptyStrings = false)]
    public string? Environment { get; set; }

    /// <summary>Optional. When set it is used verbatim as the API base address.</summary>
    public string? BaseUrl { get; set; }

    public ServerEnvironment ParseEnvironment() =>
        Enum.TryParse<EnvironmentName>(Environment?.Trim(), true, out var name) && name == EnvironmentName.Eu
            ? ServerEnvironment.Eu
            : ServerEnvironment.Us;

    private enum EnvironmentName { Us, Eu }

    public static bool IsValid(MaxioSettings s) =>
        Enum.TryParse<EnvironmentName>(s.Environment?.Trim(), true, out _)
        && (string.IsNullOrWhiteSpace(s.BaseUrl) || Uri.TryCreate(s.BaseUrl.Trim(), UriKind.Absolute, out _));
}

public static class MaxioServiceCollectionExtensions
{
    public static IServiceCollection AddMaxioBilling(this IServiceCollection services, Microsoft.Extensions.Configuration.IConfiguration configuration)
    {
        services.AddOptions<MaxioSettings>()
            .Bind(configuration.GetSection(MaxioSettings.SectionName))
            .ValidateDataAnnotations()
            .Validate(MaxioSettings.IsValid, "Maxio:Environment must be 'US' or 'EU' and Maxio:BaseUrl, when set, must be an absolute URL.")
            .ValidateOnStart();

        services.AddMaxioAdvancedBillingClient(options =>
            {
                var s = configuration.GetSection(MaxioSettings.SectionName).Get<MaxioSettings>()
                    ?? throw new InvalidOperationException("The Maxio configuration section is missing.");
                options.Environment = s.ParseEnvironment();
                options.BasicAuth = new MaxioAdvancedBilling.Core.Authentication.Basic.BasicAuthCredentials
                {
                    Username = s.ApiKey!,
                    Password = "x"
                };
                options.Server.Production.Us.Site = s.Subdomain!;
                options.Server.Production.Eu.Site = s.Subdomain!;
                if (!string.IsNullOrWhiteSpace(s.BaseUrl))
                {
                    options.Server.Production.Us.BaseUrl = s.BaseUrl.Trim();
                    options.Server.Production.Eu.BaseUrl = s.BaseUrl.Trim();
                }
                options.Timeout = TimeSpan.FromSeconds(20);   // per attempt; whole call bounded in BillingService
            })
            .ConfigurePrimaryHttpMessageHandler(() => new System.Net.Http.SocketsHttpHandler
            {
                PooledConnectionLifetime = TimeSpan.FromMinutes(5)
            });

        services.AddSingleton<Converge>();
        services.AddScoped<BillingService>();
        return services;
    }
}
