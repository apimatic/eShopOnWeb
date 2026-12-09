using System;

namespace Microsoft.eShopWeb.PublicApi.StudioEndpoints;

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

    /// <summary>Throws (naming the key, never the value) when a required setting is missing or blank.</summary>
    public void EnsureValid()
    {
        Require(ApiKey, nameof(ApiKey));
        Require(SiteId, nameof(SiteId));
        Require(Username, nameof(Username));
        Require(Password, nameof(Password));
    }

    private static void Require(string? value, string key)
    {
        if (string.IsNullOrWhiteSpace(value))
            throw new InvalidOperationException($"{SectionName}:{key} is not configured. Set it with user-secrets or the environment before starting the app.");
    }
}

/// <summary>A request the studio integration cannot carry out; carries the 4xx/5xx answer and its reason.</summary>
public class StudioException : Exception
{
    public int Status { get; }

    public StudioException(int status, string message, Exception? inner = null) : base(message, inner)
    {
        Status = status;
    }
}

/// <summary>A write whose connection failed: the provider may or may not have acted.</summary>
public class StudioUnknownOutcomeException : StudioException
{
    public StudioUnknownOutcomeException(Exception inner) : base(504, "The studio did not answer in time.", inner) { }
}
