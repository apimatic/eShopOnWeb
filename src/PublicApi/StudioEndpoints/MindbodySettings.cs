using System;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

/// <summary>Bound from the <c>Mindbody:</c> configuration section.</summary>
public class MindbodySettings
{
    public const string SECTION = "Mindbody";

    public string? ApiKey { get; set; }
    public string? SiteId { get; set; }
    public string? Username { get; set; }
    public string? Password { get; set; }

    /// <summary>Optional override of the API base address; used verbatim when set.</summary>
    public string? BaseUrl { get; set; }

    public static bool IsValid(MindbodySettings s)
    {
        return !string.IsNullOrWhiteSpace(s.ApiKey)
            && !string.IsNullOrWhiteSpace(s.SiteId)
            && int.TryParse(s.SiteId, out _)
            && !string.IsNullOrWhiteSpace(s.Username)
            && !string.IsNullOrWhiteSpace(s.Password)
            && (string.IsNullOrWhiteSpace(s.BaseUrl) || Uri.TryCreate(s.BaseUrl, UriKind.Absolute, out _));
    }
}

/// <summary>A request the studio integration cannot carry out; carries the HTTP status and a reason.</summary>
public class StudioException : Exception
{
    public int StatusCode { get; }

    public StudioException(int statusCode, string message, Exception? inner = null) : base(message, inner)
    {
        StatusCode = statusCode;
    }
}
