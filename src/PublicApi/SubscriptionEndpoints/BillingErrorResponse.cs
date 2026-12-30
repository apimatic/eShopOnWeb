using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>Error body returned by the subscription endpoints. Never carries SDK or exception internals.</summary>
public class BillingErrorResponse
{
    public int StatusCode { get; set; }
    public string Message { get; set; } = string.Empty;

    /// <summary>The billing provider's own validation messages, when it rejected the request.</summary>
    public IReadOnlyList<string>? Errors { get; set; }

    /// <summary>Correlates this response with the server logs.</summary>
    public string? TraceId { get; set; }
}
