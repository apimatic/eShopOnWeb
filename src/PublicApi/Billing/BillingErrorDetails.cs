using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.Billing;

/// <summary>Error body returned by the subscription endpoints.</summary>
public class BillingErrorDetails
{
    public int StatusCode { get; set; }
    public string Message { get; set; } = string.Empty;

    /// <summary>Reasons given by the billing provider (e.g. Maxio's validation messages), when any.</summary>
    public IReadOnlyList<string> Errors { get; set; } = Array.Empty<string>();
}
