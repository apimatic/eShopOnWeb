using MaxioAdvancedBilling.Core;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>
/// Per-call options for Maxio writes: a write is sent once, and its outcome is
/// reconciled by the endpoint instead of being re-sent by the SDK.
/// </summary>
public static class MaxioRequestOptions
{
    public static readonly RequestOptions NoRetries = new() { MaxRetries = 0 };
}
