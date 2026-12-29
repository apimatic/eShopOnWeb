using System;
using Microsoft.Extensions.Options;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

/// <summary>
/// Bound from the "Maxio" configuration section. Secrets (ApiKey) come from user-secrets or the
/// deployment's configuration provider, never from appsettings files.
/// </summary>
public class MaxioSettings
{
    public const string CONFIG_NAME = "Maxio";

    public string? ApiKey { get; set; }
    public string? Subdomain { get; set; }
    public string? ProductFamilyHandle { get; set; }

    /// <summary>Optional. When set it is used verbatim as the API base address.</summary>
    public string? BaseUrl { get; set; }

    /// <summary>Optional. Plan used by POST /api/subscriptions when the body carries no plan handle.</summary>
    public string? DefaultPlanHandle { get; set; }

    /// <summary>Per-attempt timeout for each Maxio request, in seconds.</summary>
    public int AttemptTimeoutSeconds { get; set; } = 15;

    /// <summary>Upper bound for one whole endpoint call (all Maxio requests of it), in seconds.</summary>
    public int CallBudgetSeconds { get; set; } = 60;
}

public class MaxioSettingsValidator : IValidateOptions<MaxioSettings>
{
    public ValidateOptionsResult Validate(string? name, MaxioSettings o)
    {
        var failures = new System.Collections.Generic.List<string>();
        if (string.IsNullOrWhiteSpace(o.ApiKey)) failures.Add("Maxio:ApiKey is not configured (set it via user-secrets or the environment).");
        if (string.IsNullOrWhiteSpace(o.Subdomain)) failures.Add("Maxio:Subdomain is not configured.");
        if (string.IsNullOrWhiteSpace(o.ProductFamilyHandle)) failures.Add("Maxio:ProductFamilyHandle is not configured.");
        if (!string.IsNullOrWhiteSpace(o.BaseUrl) && !Uri.TryCreate(o.BaseUrl, UriKind.Absolute, out _))
            failures.Add("Maxio:BaseUrl must be an absolute URL when set.");
        if (o.AttemptTimeoutSeconds <= 0) failures.Add("Maxio:AttemptTimeoutSeconds must be positive.");
        if (o.CallBudgetSeconds <= 0) failures.Add("Maxio:CallBudgetSeconds must be positive.");
        return failures.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(failures);
    }
}
