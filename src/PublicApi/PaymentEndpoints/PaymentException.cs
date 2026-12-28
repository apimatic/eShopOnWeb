using System;

namespace Microsoft.eShopWeb.PublicApi.PaymentEndpoints;

/// <summary>A failure with a caller-safe message and the HTTP status the API should answer with.</summary>
public class PaymentException : Exception
{
    public int StatusCode { get; }
    public string Code { get; }

    public PaymentException(int statusCode, string code, string message, Exception? inner = null) : base(message, inner)
    {
        StatusCode = statusCode;
        Code = code;
    }
}

/// <summary>A PayPal call failed. <see cref="OutcomeUnknown"/> means the write may still have landed.</summary>
public class PayPalCallException : Exception
{
    public string Operation { get; }
    public int HttpStatus { get; }
    public string? ErrorName { get; }
    public string? DebugId { get; }
    public string? Issues { get; }
    public bool OutcomeUnknown { get; }

    public PayPalCallException(string operation, int httpStatus, string message, string? errorName, string? debugId,
        string? issues, bool outcomeUnknown, Exception? inner = null) : base(message, inner)
    {
        Operation = operation;
        HttpStatus = httpStatus;
        ErrorName = errorName;
        DebugId = debugId;
        Issues = issues;
        OutcomeUnknown = outcomeUnknown;
    }

    public bool Rejected => !OutcomeUnknown && HttpStatus is >= 400 and < 500 && HttpStatus is not (401 or 403 or 429);

    /// <summary>Operator-readable summary including PayPal's own error identity.</summary>
    public string Describe() =>
        $"PayPal {Operation} failed (HTTP {HttpStatus}{(ErrorName is null ? "" : ", " + ErrorName)}{(Issues is null ? "" : ", issue: " + Issues)}): {Message}{(DebugId is null ? "" : " [paypal-debug-id " + DebugId + "]")}";
}
