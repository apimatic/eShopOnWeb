using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>
/// The <c>Mindbody:</c> configuration section. None of the values are hard-coded anywhere; they come from
/// configuration (user-secrets / environment) only.
/// </summary>
public class MindbodySettings
{
    public const string CONFIG_NAME = "Mindbody";

    public string? ApiKey { get; set; }
    public string? SiteId { get; set; }
    public string? Username { get; set; }
    public string? Password { get; set; }

    /// <summary>Optional override for the API's base address; used verbatim when set.</summary>
    public string? BaseUrl { get; set; }

    /// <summary>Fails the host at startup when a setting is missing or blank. Never echoes a value.</summary>
    public void EnsureValid()
    {
        var missing = new List<string>();
        if (string.IsNullOrWhiteSpace(ApiKey)) missing.Add($"{CONFIG_NAME}:{nameof(ApiKey)}");
        if (string.IsNullOrWhiteSpace(SiteId)) missing.Add($"{CONFIG_NAME}:{nameof(SiteId)}");
        if (string.IsNullOrWhiteSpace(Username)) missing.Add($"{CONFIG_NAME}:{nameof(Username)}");
        if (string.IsNullOrWhiteSpace(Password)) missing.Add($"{CONFIG_NAME}:{nameof(Password)}");
        if (missing.Count > 0)
        {
            throw new InvalidOperationException(
                "Mindbody is not configured. Set " + string.Join(", ", missing) +
                " (user-secrets or environment) before starting the app.");
        }

        if (!string.IsNullOrWhiteSpace(BaseUrl) && !Uri.TryCreate(BaseUrl, UriKind.Absolute, out _))
        {
            throw new InvalidOperationException($"{CONFIG_NAME}:{nameof(BaseUrl)} must be an absolute URL when set.");
        }
    }
}

/// <summary>A request the studio integration cannot carry out; answered as a 4xx/5xx with the reason.</summary>
public class StudioException : Exception
{
    public int StatusCode { get; }

    public StudioException(int statusCode, string reason, Exception? inner = null) : base(reason, inner)
    {
        StatusCode = statusCode;
    }
}

/// <summary>A write whose connection failed after Mindbody may have acted on it.</summary>
public class StudioOutcomeUnknownException : Exception
{
    public StudioOutcomeUnknownException(Exception inner) : base("outcome unknown", inner) { }
}
