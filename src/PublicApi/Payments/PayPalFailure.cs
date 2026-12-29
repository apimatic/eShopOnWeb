using System;
using System.Collections.Generic;
using System.Linq;

namespace Microsoft.eShopWeb.PublicApi.Payments;

/// <summary>A failed PayPal call, reduced to what the application may act on. Never carries request data.</summary>
public sealed class PayPalFailure : Exception
{
    public PayPalFailure(string operation, int status, IReadOnlyList<string> issues, string? debugId, bool ambiguous, Exception inner)
        : base($"PayPal {operation} failed (status {status}).", inner)
    {
        Operation = operation;
        Status = status;
        Issues = issues;
        DebugId = debugId;
        Ambiguous = ambiguous;
    }

    public string Operation { get; }
    /// <summary>HTTP status PayPal answered with; 0 when nothing answered.</summary>
    public int Status { get; }
    public IReadOnlyList<string> Issues { get; }
    public string? DebugId { get; }
    /// <summary>The write may have been carried out by PayPal (no usable answer): settle it, do not report plain failure.</summary>
    public bool Ambiguous { get; }
    public bool NotFound => Status == 404;
    public bool HasIssue(params string[] fragments) =>
        Issues.Any(i => fragments.Any(f => i.Contains(f, StringComparison.OrdinalIgnoreCase)));
}
