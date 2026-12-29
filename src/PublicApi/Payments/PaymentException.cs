using System;

namespace Microsoft.eShopWeb.PublicApi.Payments;

/// <summary>A failure to present to the caller with a specific HTTP status.</summary>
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

/// <summary>A failed PayPal call, translated by <see cref="PayPalGateway"/>. Carries no request data.</summary>
public sealed class PayPalException : Exception
{
    public int? HttpStatus { get; }
    public string? ErrorName { get; }
    public string? DebugId { get; }
    public string[] Issues { get; }
    /// <summary>True when the connection dropped / timed out and the write may or may not have happened.</summary>
    public bool OutcomeUnknown { get; }
    public string Operation { get; }

    public PayPalException(string operation, string message, int? httpStatus, string? errorName, string? debugId, string[] issues, bool outcomeUnknown, Exception? inner = null)
        : base(message, inner)
    {
        Operation = operation;
        HttpStatus = httpStatus;
        ErrorName = errorName;
        DebugId = debugId;
        Issues = issues;
        OutcomeUnknown = outcomeUnknown;
    }

    public bool HasIssue(params string[] fragments)
    {
        foreach (var i in Issues)
            foreach (var f in fragments)
                if (i.Contains(f, StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    /// <summary>Maps to the status shown to our caller (our credentials / PayPal outages are never the caller's fault).</summary>
    public int CallerStatus => HttpStatus switch
    {
        400 or 422 => 422,
        404 => 404,
        409 => 409,
        _ => 502,
    };
}
