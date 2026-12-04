using System;
using System.Linq;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>The <c>Mindbody:</c> configuration section. No value has a default or is hard-coded.</summary>
public class MindbodySettings
{
    public const string SectionName = "Mindbody";

    public string? ApiKey { get; set; }
    public string? SiteId { get; set; }
    public string? Username { get; set; }
    public string? Password { get; set; }
    /// <summary>Optional. When set it is the API's base address, used verbatim.</summary>
    public string? BaseUrl { get; set; }
}

/// <summary>Refuses to start the host when a Mindbody setting is missing or blank (names only, never values).</summary>
public sealed class MindbodySettingsValidator : IValidateOptions<MindbodySettings>
{
    public ValidateOptionsResult Validate(string? name, MindbodySettings o)
    {
        var missing = new[]
        {
            (nameof(o.ApiKey), o.ApiKey), (nameof(o.SiteId), o.SiteId),
            (nameof(o.Username), o.Username), (nameof(o.Password), o.Password),
        }.Where(p => string.IsNullOrWhiteSpace(p.Item2)).Select(p => $"{MindbodySettings.SectionName}:{p.Item1}").ToList();

        if (missing.Count > 0)
            return ValidateOptionsResult.Fail($"Mindbody settings are not configured: {string.Join(", ", missing)}. Set them with user-secrets or the environment.");

        if (!string.IsNullOrWhiteSpace(o.BaseUrl) && !Uri.TryCreate(o.BaseUrl, UriKind.Absolute, out _))
            return ValidateOptionsResult.Fail($"{MindbodySettings.SectionName}:BaseUrl is not an absolute URL.");

        return ValidateOptionsResult.Success;
    }
}

/// <summary>A request the studio feature cannot carry out. The status is a 4xx the caller can act on, or a 5xx when the studio is at fault.</summary>
public class StudioException : Exception
{
    public int StatusCode { get; }
    public StudioException(int statusCode, string reason, Exception? inner = null) : base(reason, inner) => StatusCode = statusCode;
}

/// <summary>A Mindbody write whose connection failed after the studio may have acted.</summary>
public sealed class UnknownOutcomeException : Exception
{
    public UnknownOutcomeException(string what, Exception inner) : base($"{what}: outcome unknown", inner) { }
}
