using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>The <c>Mindbody:</c> configuration section.</summary>
public class MindbodySettings
{
    public const string SectionName = "Mindbody";

    public string? ApiKey { get; set; }
    public string? SiteId { get; set; }
    public string? Username { get; set; }
    public string? Password { get; set; }

    /// <summary>Optional override of the API base address, used verbatim.</summary>
    public string? BaseUrl { get; set; }

    /// <summary>Names of the settings that are missing or invalid (never their values).</summary>
    public IReadOnlyList<string> Problems()
    {
        var problems = new List<string>();
        if (string.IsNullOrWhiteSpace(ApiKey)) problems.Add($"{SectionName}:ApiKey is not configured");
        if (string.IsNullOrWhiteSpace(SiteId)) problems.Add($"{SectionName}:SiteId is not configured");
        if (string.IsNullOrWhiteSpace(Username)) problems.Add($"{SectionName}:Username is not configured");
        if (string.IsNullOrWhiteSpace(Password)) problems.Add($"{SectionName}:Password is not configured");
        if (!string.IsNullOrWhiteSpace(BaseUrl) &&
            !(Uri.TryCreate(BaseUrl, UriKind.Absolute, out var u) && (u.Scheme == Uri.UriSchemeHttp || u.Scheme == Uri.UriSchemeHttps)))
            problems.Add($"{SectionName}:BaseUrl is not an absolute http(s) address");
        return problems;
    }
}

public static class MindbodyServiceCollectionExtensions
{
    /// <summary>Binds the settings and refuses to start the host when one is missing or blank.</summary>
    public static IServiceCollection AddStudio(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<MindbodySettings>()
            .Bind(configuration.GetSection(MindbodySettings.SectionName))
            .ValidateOnStart();
        services.AddSingleton<IValidateOptions<MindbodySettings>, MindbodySettingsValidator>();
        services.AddSingleton<MindbodyGateway>();
        services.AddSingleton<SiteClock>();
        services.AddSingleton<ClaimStore>();
        services.AddScoped<StudioService>();
        return services;
    }

    private sealed class MindbodySettingsValidator : IValidateOptions<MindbodySettings>
    {
        public ValidateOptionsResult Validate(string? name, MindbodySettings options)
        {
            var problems = options.Problems();
            return problems.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(problems.ToArray());
        }
    }
}
