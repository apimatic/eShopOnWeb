using System;
using System.Collections.Generic;
using System.Linq;

namespace Microsoft.eShopWeb.PublicApi.PayPal;

/// <summary>A failed PayPal call, normalised from the SDK's exception family.</summary>
public class PayPalFailure : Exception
{
    public PayPalFailure(string operation, int? status, string? name, string message, string? debugId,
        IReadOnlyList<string> issues, bool outcomeUnknown, Exception? inner = null)
        : base(message, inner)
    {
        Operation = operation;
        Status = status;
        Name = name;
        DebugId = debugId;
        Issues = issues;
        OutcomeUnknown = outcomeUnknown;
    }

    public string Operation { get; }
    /// <summary>HTTP status PayPal answered with; null when nothing usable answered.</summary>
    public int? Status { get; }
    public string? Name { get; }
    public string? DebugId { get; }
    public IReadOnlyList<string> Issues { get; }
    /// <summary>True when the call may have been carried out by PayPal (timeout, dropped connection, unreadable 2xx).</summary>
    public bool OutcomeUnknown { get; }

    public bool IsClientError => Status is >= 400 and < 500;
    public bool IsConflictOrRejected => Status is 409 or 422;
    public bool IsNotFound => Status == 404;

    public bool HasIssue(params string[] fragments)
        => Issues.Any(i => fragments.Any(f => i.Contains(f, StringComparison.OrdinalIgnoreCase)))
           || (Name != null && fragments.Any(f => Name.Contains(f, StringComparison.OrdinalIgnoreCase)));

    /// <summary>Caller-safe description: PayPal's own error name/issues, never SDK internals.</summary>
    public string Describe()
    {
        var parts = new List<string>();
        if (!string.IsNullOrWhiteSpace(Name)) parts.Add(Name!);
        if (Issues.Count > 0) parts.Add(string.Join(", ", Issues));
        var detail = parts.Count > 0 ? string.Join(": ", parts) : Message;
        return detail;
    }
}
