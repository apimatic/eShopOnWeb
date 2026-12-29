using System.Linq;
using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.Infrastructure.Payments;

/// <summary>A failed PayPal call, reduced to what the application needs (no SDK types leak out of the gateway).</summary>
public class PayPalCallException : Exception
{
    public string Operation { get; }
    public int? HttpStatus { get; }
    public string? ErrorName { get; }
    public string? DebugId { get; }
    public IReadOnlyList<string> Issues { get; }
    /// <summary>True when PayPal may have acted (no usable answer): the caller must not report plain failure.</summary>
    public bool OutcomeUnknown { get; }

    public PayPalCallException(string operation, int? httpStatus, string? errorName, string? message, string? debugId,
        IReadOnlyList<string> issues, bool outcomeUnknown, Exception? inner = null)
        : base($"{operation} failed" + (httpStatus is null ? "" : $" (HTTP {httpStatus})") +
               (string.IsNullOrEmpty(errorName) ? "" : $": {errorName}") +
               (string.IsNullOrEmpty(message) ? "" : $" - {message}") +
               (issues.Count == 0 ? "" : $" [{string.Join(", ", issues)}]") +
               (string.IsNullOrEmpty(debugId) ? "" : $" (debug_id {debugId})"), inner)
    {
        Operation = operation;
        HttpStatus = httpStatus;
        ErrorName = errorName;
        DebugId = debugId;
        Issues = issues;
        OutcomeUnknown = outcomeUnknown;
    }

    public bool HasIssue(string fragment) =>
        Issues.Any(i => i.Contains(fragment, StringComparison.OrdinalIgnoreCase));
}
