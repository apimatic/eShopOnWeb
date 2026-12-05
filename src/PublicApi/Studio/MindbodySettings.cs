using System;
using System.Collections.Generic;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Studio;

/// <summary>Bound from the "Mindbody:" configuration section (user-secrets in development).</summary>
public class MindbodySettings
{
    public const string SectionName = "Mindbody";

    public string? ApiKey { get; set; }
    public string? SiteId { get; set; }
    public string? Username { get; set; }
    public string? Password { get; set; }
    /// <summary>Optional override; when set it is used verbatim as the API base address.</summary>
    public string? BaseUrl { get; set; }
}

public class MindbodySettingsValidator : IValidateOptions<MindbodySettings>
{
    public ValidateOptionsResult Validate(string? name, MindbodySettings options)
    {
        var errors = new List<string>();
        void Require(string key, string? value)
        {
            if (string.IsNullOrWhiteSpace(value))
                errors.Add($"{MindbodySettings.SectionName}:{key} is not configured.");
        }
        Require(nameof(options.ApiKey), options.ApiKey);
        Require(nameof(options.SiteId), options.SiteId);
        Require(nameof(options.Username), options.Username);
        Require(nameof(options.Password), options.Password);
        if (!string.IsNullOrWhiteSpace(options.BaseUrl) &&
            !(Uri.TryCreate(options.BaseUrl, UriKind.Absolute, out var uri) &&
              (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps)))
        {
            errors.Add($"{MindbodySettings.SectionName}:BaseUrl must be an absolute http(s) URL when set.");
        }
        return errors.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(errors);
    }
}

/// <summary>An expected refusal: carries the 4xx/5xx status and the reason the endpoint answers with.</summary>
public class StudioException : Exception
{
    public int StatusCode { get; }
    public StudioException(int statusCode, string message, Exception? inner = null) : base(message, inner)
    {
        StatusCode = statusCode;
    }
}
