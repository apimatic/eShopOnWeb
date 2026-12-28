using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using System.ComponentModel.DataAnnotations;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>Bound from the <c>Maxio:</c> configuration section. No value is hard-coded anywhere.</summary>
public class MaxioSettings : IValidatableObject
{
    public const string SectionName = "Maxio";

    /// <summary>Maxio API key (secret: user-secrets / environment / key vault only).</summary>
    public string? ApiKey { get; set; }

    /// <summary>Maxio site subdomain; used to derive the API address unless <see cref="BaseUrl"/> is set.</summary>
    public string? Subdomain { get; set; }

    /// <summary>Handle of the product family whose products are the offered plans.</summary>
    public string? ProductFamilyHandle { get; set; }

    /// <summary>Optional override: used verbatim as the API base address.</summary>
    public string? BaseUrl { get; set; }

    /// <summary>Per-attempt timeout towards Maxio.</summary>
    public TimeSpan AttemptTimeout { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>Total budget of one endpoint call (all attempts, all Maxio calls).</summary>
    public TimeSpan CallBudget { get; set; } = TimeSpan.FromSeconds(90);

    public IEnumerable<ValidationResult> Validate(ValidationContext validationContext)
    {
        if (string.IsNullOrWhiteSpace(ApiKey))
            yield return new ValidationResult("Maxio:ApiKey is not configured (set it via user-secrets or environment).", new[] { nameof(ApiKey) });
        if (string.IsNullOrWhiteSpace(ProductFamilyHandle))
            yield return new ValidationResult("Maxio:ProductFamilyHandle is not configured.", new[] { nameof(ProductFamilyHandle) });
        if (string.IsNullOrWhiteSpace(Subdomain) && string.IsNullOrWhiteSpace(BaseUrl))
            yield return new ValidationResult("Either Maxio:Subdomain or Maxio:BaseUrl must be configured.", new[] { nameof(Subdomain), nameof(BaseUrl) });
        if (!string.IsNullOrWhiteSpace(BaseUrl) && !Uri.TryCreate(BaseUrl, UriKind.Absolute, out _))
            yield return new ValidationResult("Maxio:BaseUrl is not an absolute URL.", new[] { nameof(BaseUrl) });
    }
}
