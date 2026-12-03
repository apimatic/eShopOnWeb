using System;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>Bound from the <c>Mindbody:</c> configuration section.</summary>
public class MindbodyOptions
{
    public const string SectionName = "Mindbody";

    public string? ApiKey { get; set; }
    public string? SiteId { get; set; }
    public string? Username { get; set; }
    public string? Password { get; set; }

    /// <summary>Optional override of the API base address; used verbatim when set.</summary>
    public string? BaseUrl { get; set; }

    public static bool IsValid(MindbodyOptions o) =>
        !string.IsNullOrWhiteSpace(o.ApiKey)
        && !string.IsNullOrWhiteSpace(o.SiteId)
        && !string.IsNullOrWhiteSpace(o.Username)
        && !string.IsNullOrWhiteSpace(o.Password)
        && (string.IsNullOrWhiteSpace(o.BaseUrl) || Uri.TryCreate(o.BaseUrl, UriKind.Absolute, out _));
}

/// <summary>
/// A request the studio integration cannot carry out. The middleware answers with <see cref="StatusCode"/> (4xx)
/// and the message as the reason.
/// </summary>
public class StudioException : Exception
{
    public StudioException(int statusCode, string message, Exception? inner = null) : base(message, inner)
    {
        StatusCode = statusCode;
    }

    public int StatusCode { get; }

    /// <summary>True when Mindbody may or may not have acted (timeout, dropped connection, unreadable answer).</summary>
    public bool OutcomeUnknown { get; init; }
}
