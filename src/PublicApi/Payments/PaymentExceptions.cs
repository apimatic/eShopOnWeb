using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;

namespace Microsoft.eShopWeb.PublicApi.Payments;

/// <summary>A failure the caller can act on, carrying the HTTP status and a stable machine-readable code.</summary>
public sealed class PaymentProblem : Exception
{
    public int Status { get; }
    public string Code { get; }

    public PaymentProblem(int status, string code, string message, Exception? inner = null) : base(message, inner)
    {
        Status = status;
        Code = code;
    }

    public static PaymentProblem NotFound(string what) => new(404, "not_found", $"{what} was not found.");
    public static PaymentProblem Conflict(string code, string message) => new(409, code, message);
    public static PaymentProblem Invalid(string message) => new(400, "invalid_request", message);
}

/// <summary>A PayPal call that failed; no SDK type or body ever reaches the caller.</summary>
public sealed class PayPalCallException : Exception
{
    public string Operation { get; }
    public HttpStatusCode? StatusCode { get; }
    public IReadOnlyList<string> Issues { get; }
    public string? DebugId { get; }
    /// <summary>True when no usable answer came back: the write may or may not have happened.</summary>
    public bool OutcomeUnknown { get; }

    public PayPalCallException(string operation, HttpStatusCode? status, IReadOnlyList<string> issues, string? debugId,
        bool outcomeUnknown, Exception inner)
        : base($"PayPal {operation} failed" + (status is null ? "" : $" (HTTP {(int)status})") +
               (issues.Count > 0 ? $": {string.Join(",", issues)}" : ""), inner)
    {
        Operation = operation;
        StatusCode = status;
        Issues = issues;
        DebugId = debugId;
        OutcomeUnknown = outcomeUnknown;
    }

    public bool HasIssue(string fragment) =>
        Issues.Any(i => i.Contains(fragment, StringComparison.OrdinalIgnoreCase));

    public bool IsNotFound => StatusCode == HttpStatusCode.NotFound;
}
