using System;
using System.ComponentModel.DataAnnotations;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>
/// Bound from the "Maxio:" configuration section. Nothing is defaulted: every deployment
/// (user-secrets in development, environment variables / a secret store elsewhere) supplies its own.
/// </summary>
public class MaxioSettings : IValidatableObject
{
    public const string SectionName = "Maxio";

    public string? ApiKey { get; set; }

    /// <summary>Maxio site subdomain. Required unless <see cref="BaseUrl"/> is set.</summary>
    public string? Subdomain { get; set; }

    /// <summary>Handle of the product family whose plans this app offers.</summary>
    public string? ProductFamilyHandle { get; set; }

    /// <summary>Optional override; when set it is used verbatim as the API base address.</summary>
    public string? BaseUrl { get; set; }

    /// <summary>Total budget for one whole request (every SDK call of the handler). Not a secret.</summary>
    public int CallBudgetSeconds { get; set; } = 30;

    public System.Collections.Generic.IEnumerable<ValidationResult> Validate(ValidationContext validationContext)
    {
        if (string.IsNullOrWhiteSpace(ApiKey))
            yield return new ValidationResult("Maxio:ApiKey is not configured.", new[] { nameof(ApiKey) });
        if (string.IsNullOrWhiteSpace(ProductFamilyHandle))
            yield return new ValidationResult("Maxio:ProductFamilyHandle is not configured.", new[] { nameof(ProductFamilyHandle) });
        if (string.IsNullOrWhiteSpace(BaseUrl))
        {
            if (string.IsNullOrWhiteSpace(Subdomain))
                yield return new ValidationResult("Maxio:Subdomain is not configured (or set Maxio:BaseUrl).", new[] { nameof(Subdomain) });
        }
        else if (!Uri.TryCreate(BaseUrl, UriKind.Absolute, out _))
        {
            yield return new ValidationResult("Maxio:BaseUrl is not an absolute URL.", new[] { nameof(BaseUrl) });
        }
        if (CallBudgetSeconds <= 0)
            yield return new ValidationResult("Maxio:CallBudgetSeconds must be positive.", new[] { nameof(CallBudgetSeconds) });
    }
}
