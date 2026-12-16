using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.PublicApi.Payments;

public sealed class PaymentException : Exception
{
    public PaymentException(
        int statusCode,
        string code,
        string message,
        int? providerStatusCode = null,
        string? providerErrorName = null,
        string? debugId = null,
        IReadOnlyList<string>? issues = null,
        bool isUnknownOutcome = false,
        Exception? innerException = null)
        : base(message, innerException)
    {
        StatusCode = statusCode;
        Code = code;
        ProviderStatusCode = providerStatusCode;
        ProviderErrorName = providerErrorName;
        DebugId = debugId;
        Issues = issues ?? Array.Empty<string>();
        IsUnknownOutcome = isUnknownOutcome;
    }

    public int StatusCode { get; }
    public string Code { get; }
    public int? ProviderStatusCode { get; }
    public string? ProviderErrorName { get; }
    public string? DebugId { get; }
    public IReadOnlyList<string> Issues { get; }
    public bool IsUnknownOutcome { get; }
}
