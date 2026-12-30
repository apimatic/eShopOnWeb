using System;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>
/// Maxio Advanced Billing settings, bound from the <c>Maxio</c> configuration section.
/// Values come from configuration only (user-secrets in development, the host's secret store / environment
/// variables such as <c>Maxio__ApiKey</c> in deployments) — never from a checked-in file.
/// </summary>
public sealed class MaxioSettings : IValidatableObject
{
    public const string SectionName = "Maxio";

    /// <summary><c>Maxio:ApiKey</c> — the site's API key (sent as the Basic-auth user name). Secret.</summary>
    public string? ApiKey { get; set; }

    /// <summary><c>Maxio:Subdomain</c> — the Maxio site subdomain; selects the site the API calls go to.</summary>
    public string? Subdomain { get; set; }

    /// <summary><c>Maxio:ProductFamilyHandle</c> — handle of the product family whose products are the plans on offer.</summary>
    public string? ProductFamilyHandle { get; set; }

    /// <summary>
    /// <c>Maxio:BaseUrl</c> — optional. When set it is used verbatim as the API base address instead of
    /// deriving one from <see cref="Subdomain"/> (EU sites, proxies, mocks).
    /// </summary>
    public string? BaseUrl { get; set; }

    /// <summary>Per-attempt timeout for one HTTP request to Maxio.</summary>
    public TimeSpan AttemptTimeout { get; set; } = TimeSpan.FromSeconds(10);

    /// <summary>Total budget for a read endpoint's Maxio work (also cut short when the caller disconnects).</summary>
    public TimeSpan ReadBudget { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>Total budget for a write endpoint's Maxio work. Not tied to the caller's connection.</summary>
    public TimeSpan WriteBudget { get; set; } = TimeSpan.FromSeconds(45);

    /// <summary>Maximum concurrent HTTP requests this process sends to Maxio.</summary>
    public int MaxConcurrentRequests { get; set; } = 4;

    public IEnumerable<ValidationResult> Validate(ValidationContext validationContext)
    {
        // Messages name the configuration key only — never the value, present or absent.
        if (string.IsNullOrWhiteSpace(ApiKey))
            yield return new ValidationResult("Maxio:ApiKey is not configured. Set it via user-secrets, an environment variable (Maxio__ApiKey) or your secret store.", new[] { nameof(ApiKey) });

        if (string.IsNullOrWhiteSpace(ProductFamilyHandle))
            yield return new ValidationResult("Maxio:ProductFamilyHandle is not configured.", new[] { nameof(ProductFamilyHandle) });

        if (string.IsNullOrWhiteSpace(BaseUrl))
        {
            if (string.IsNullOrWhiteSpace(Subdomain))
                yield return new ValidationResult("Maxio:Subdomain is not configured (required unless Maxio:BaseUrl is set).", new[] { nameof(Subdomain) });
        }
        else if (!Uri.TryCreate(BaseUrl, UriKind.Absolute, out var uri) || (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp))
        {
            yield return new ValidationResult("Maxio:BaseUrl must be an absolute http(s) URL.", new[] { nameof(BaseUrl) });
        }

        if (AttemptTimeout <= TimeSpan.Zero || ReadBudget <= TimeSpan.Zero || WriteBudget <= TimeSpan.Zero)
            yield return new ValidationResult("Maxio timeouts must be positive.");

        if (MaxConcurrentRequests < 1)
            yield return new ValidationResult("Maxio:MaxConcurrentRequests must be at least 1.");
    }
}
