using System;
using System.Net;

namespace Microsoft.eShopWeb.PublicApi.Payments;

public sealed class PayPalOperationException : Exception
{
    public PayPalOperationException(
        string message,
        HttpStatusCode? providerStatusCode = null,
        string? providerErrorName = null,
        string? providerErrorCode = null,
        string? debugId = null,
        bool isUnknownOutcome = false,
        bool requiresBrowserApproval = false,
        Exception? innerException = null)
        : base(message, innerException)
    {
        ProviderStatusCode = providerStatusCode;
        ProviderErrorName = providerErrorName;
        ProviderErrorCode = providerErrorCode;
        DebugId = debugId;
        IsUnknownOutcome = isUnknownOutcome;
        RequiresBrowserApproval = requiresBrowserApproval;
    }

    public HttpStatusCode? ProviderStatusCode { get; }
    public string? ProviderErrorName { get; }
    public string? ProviderErrorCode { get; }
    public string? DebugId { get; }
    public bool IsUnknownOutcome { get; }
    public bool RequiresBrowserApproval { get; }
}
