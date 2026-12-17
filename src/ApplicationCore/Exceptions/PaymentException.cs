using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.ApplicationCore.Exceptions;

public class PaymentException : Exception
{
    public PaymentException(
        int statusCode,
        string message,
        string code = "payment_error",
        int? providerStatusCode = null,
        string? providerDebugId = null,
        bool isProviderError = false,
        bool outcomeUnknown = false,
        Exception? innerException = null)
        : base(message, innerException)
    {
        StatusCode = statusCode;
        Code = code;
        ProviderStatusCode = providerStatusCode;
        ProviderDebugId = providerDebugId;
        IsProviderError = isProviderError;
        OutcomeUnknown = outcomeUnknown;
    }

    public int StatusCode { get; }
    public string Code { get; }
    public int? ProviderStatusCode { get; }
    public string? ProviderDebugId { get; }
    public bool IsProviderError { get; }
    public bool OutcomeUnknown { get; }
}

public class PaymentProviderException : PaymentException
{
    public PaymentProviderException(
        int statusCode,
        string message,
        string code,
        int? providerStatusCode = null,
        string? providerDebugId = null,
        bool outcomeUnknown = false,
        IReadOnlyList<string>? providerIssues = null,
        Exception? innerException = null)
        : base(statusCode, message, code, providerStatusCode, providerDebugId, true, outcomeUnknown, innerException)
    {
        ProviderIssues = providerIssues ?? Array.Empty<string>();
    }

    public IReadOnlyList<string> ProviderIssues { get; }
}
