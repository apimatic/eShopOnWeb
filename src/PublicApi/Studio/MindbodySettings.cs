using System;
using Microsoft.Extensions.Configuration;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>
/// Live view over the <c>Mindbody:</c> configuration section. Every property reads the configuration on each
/// access, so a rotated secret (a reloading provider) is picked up without a restart.
/// </summary>
public sealed class MindbodySettings
{
    public const string Section = "Mindbody";
    private readonly IConfiguration _configuration;

    public MindbodySettings(IConfiguration configuration) => _configuration = configuration;

    public string ApiKey => _configuration[$"{Section}:ApiKey"] ?? string.Empty;
    public string SiteId => _configuration[$"{Section}:SiteId"] ?? string.Empty;
    public string Username => _configuration[$"{Section}:Username"] ?? string.Empty;
    public string Password => _configuration[$"{Section}:Password"] ?? string.Empty;
    /// <summary>Optional override of the API's base address; used verbatim when set.</summary>
    public string? BaseUrl => string.IsNullOrWhiteSpace(_configuration[$"{Section}:BaseUrl"]) ? null : _configuration[$"{Section}:BaseUrl"];

    /// <summary>Refuses to let the host start when a required setting is missing or blank.</summary>
    public void Validate()
    {
        foreach (var (key, value) in new[]
        {
            ("ApiKey", ApiKey), ("SiteId", SiteId), ("Username", Username), ("Password", Password),
        })
        {
            if (string.IsNullOrWhiteSpace(value))
                throw new InvalidOperationException($"{Section}:{key} is not configured. Set it with user-secrets or your secret store before starting the app.");
        }

        if (BaseUrl is not null && !Uri.TryCreate(BaseUrl, UriKind.Absolute, out _))
            throw new InvalidOperationException($"{Section}:BaseUrl is not an absolute URL.");
    }
}
