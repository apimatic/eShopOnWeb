using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// Bound from the <c>Maxio</c> configuration section. Values come from user-secrets (development) or the
/// deployment's environment / secret store — never from a file in the repository.
/// </summary>
public sealed class MaxioSettings : IValidatableObject
{
    public const string SectionName = "Maxio";

    /// <summary><c>Maxio:ApiKey</c> — the site API key (Basic-auth username).</summary>
    public string? ApiKey { get; set; }

    /// <summary><c>Maxio:Subdomain</c> — the site subdomain; the API host is derived from it unless <see cref="BaseUrl"/> is set.</summary>
    public string? Subdomain { get; set; }

    /// <summary><c>Maxio:ProductFamilyHandle</c> — the product family whose products are the subscription plans.</summary>
    public string? ProductFamilyHandle { get; set; }

    /// <summary><c>Maxio:BaseUrl</c> — optional; when set it is used verbatim as the API base address.</summary>
    public string? BaseUrl { get; set; }

    /// <summary>Per-attempt timeout for one Maxio HTTP request.</summary>
    public TimeSpan AttemptTimeout { get; set; } = TimeSpan.FromSeconds(10);

    /// <summary>Retries for transient failures on retry-safe calls.</summary>
    public int MaxRetries { get; set; } = 2;

    /// <summary>The whole budget one API request may spend talking to Maxio, all calls included.</summary>
    public TimeSpan RequestBudget { get; set; } = TimeSpan.FromSeconds(45);

    public IEnumerable<ValidationResult> Validate(ValidationContext validationContext)
    {
        // Messages name the missing key and never echo a value.
        if (string.IsNullOrWhiteSpace(ApiKey))
            yield return new ValidationResult($"{SectionName}:ApiKey is not configured. Set it via user-secrets or the environment.", [nameof(ApiKey)]);
        if (string.IsNullOrWhiteSpace(ProductFamilyHandle))
            yield return new ValidationResult($"{SectionName}:ProductFamilyHandle is not configured.", [nameof(ProductFamilyHandle)]);
        if (string.IsNullOrWhiteSpace(BaseUrl))
        {
            if (string.IsNullOrWhiteSpace(Subdomain))
                yield return new ValidationResult($"Either {SectionName}:Subdomain or {SectionName}:BaseUrl must be configured.", [nameof(Subdomain)]);
        }
        else if (!Uri.TryCreate(BaseUrl, UriKind.Absolute, out var uri) || (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp))
        {
            yield return new ValidationResult($"{SectionName}:BaseUrl must be an absolute http(s) URL.", [nameof(BaseUrl)]);
        }
        if (AttemptTimeout <= TimeSpan.Zero)
            yield return new ValidationResult($"{SectionName}:AttemptTimeout must be positive.", [nameof(AttemptTimeout)]);
        if (RequestBudget <= TimeSpan.Zero)
            yield return new ValidationResult($"{SectionName}:RequestBudget must be positive.", [nameof(RequestBudget)]);
        if (MaxRetries < 0)
            yield return new ValidationResult($"{SectionName}:MaxRetries must not be negative.", [nameof(MaxRetries)]);
    }
}
