using System;
using Microsoft.Extensions.Configuration;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>The <c>Mindbody:</c> configuration section.</summary>
public class MindbodySettings
{
    public const string CONFIG_NAME = "Mindbody";

    public string? ApiKey { get; set; }
    public string? SiteId { get; set; }
    public string? Username { get; set; }
    public string? Password { get; set; }
    /// <summary>Optional override of the API's base address; used verbatim when set.</summary>
    public string? BaseUrl { get; set; }

    public int SiteIdNumber => int.Parse(SiteId!, System.Globalization.CultureInfo.InvariantCulture);

    public static MindbodySettings Load(IConfiguration configuration)
    {
        var settings = configuration.GetSection(CONFIG_NAME).Get<MindbodySettings>() ?? new MindbodySettings();
        settings.Validate();
        return settings;
    }

    /// <summary>Refuses to let the host start with a missing or blank setting. Never echoes a value.</summary>
    public void Validate()
    {
        void Require(string? value, string key)
        {
            if (string.IsNullOrWhiteSpace(value))
            {
                throw new InvalidOperationException($"{CONFIG_NAME}:{key} is not configured. Set it with user-secrets, an environment variable ({CONFIG_NAME}__{key}) or your secret store.");
            }
        }

        Require(ApiKey, nameof(ApiKey));
        Require(SiteId, nameof(SiteId));
        Require(Username, nameof(Username));
        Require(Password, nameof(Password));

        if (!int.TryParse(SiteId, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out _))
        {
            throw new InvalidOperationException($"{CONFIG_NAME}:{nameof(SiteId)} must be an integer.");
        }

        if (!string.IsNullOrWhiteSpace(BaseUrl) && !Uri.TryCreate(BaseUrl, UriKind.Absolute, out _))
        {
            throw new InvalidOperationException($"{CONFIG_NAME}:{nameof(BaseUrl)} must be an absolute URL when set.");
        }
    }
}
