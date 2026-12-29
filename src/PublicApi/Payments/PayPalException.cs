using System;

namespace Microsoft.eShopWeb.PublicApi.Payments;

/// <summary>A failed or unknown-outcome PayPal call, already stripped of SDK types and of any request data.</summary>
public class PayPalException : Exception
{
    public PayPalException(string operation, int? status, string? name, string? issue, string? debugId, string message, bool unknownOutcome = false, Exception? inner = null)
        : base(message, inner)
    {
        Operation = operation; Status = status; Name = name; Issue = issue; DebugId = debugId; UnknownOutcome = unknownOutcome;
    }

    public string Operation { get; }
    public int? Status { get; }
    public string? Name { get; }
    public string? Issue { get; }
    public string? DebugId { get; }
    /// <summary>The connection died or timed out; PayPal may or may not have acted.</summary>
    public bool UnknownOutcome { get; }
    public bool IsClientRefusal => Status is >= 400 and < 500;
}

/// <summary>An application-level refusal with the HTTP status and a stable code the caller can act on.</summary>
public class PaymentProblem : Exception
{
    public PaymentProblem(int status, string code, string message) : base(message) { Status = status; Code = code; }
    public int Status { get; }
    public string Code { get; }
}
