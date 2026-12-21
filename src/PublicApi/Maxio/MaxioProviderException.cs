using System;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>
/// The single failure type the Maxio integration boundary throws: every SDK exception
/// (typed API errors, raw errors, deserialization failures, transport failures, auth
/// failures) is translated into this at the service boundary, carrying only a caller-safe
/// message and — when the provider answered — the provider's HTTP status. The exception
/// middleware maps it to a response status.
/// </summary>
public class MaxioProviderException : Exception
{
    public MaxioProviderException(string message, int? providerStatusCode, Exception? innerException)
        : base(message, innerException)
    {
        ProviderStatusCode = providerStatusCode;
    }

    /// <summary>The provider's HTTP status, when the provider answered with an error.</summary>
    public int? ProviderStatusCode { get; }
}