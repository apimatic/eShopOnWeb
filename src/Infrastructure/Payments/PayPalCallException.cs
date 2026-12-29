using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.Infrastructure.Payments;

/// <summary>Provider error body identity fields (PayPal name/message/debug_id/issues).</summary>
public sealed record PayPalErrorInfo(string? Name, string? Message, string? DebugId, IReadOnlyList<string> Issues);

/// <summary>
/// A PayPal call failed. <see cref="OutcomeUnknown"/> means a write may have landed (transport failure,
/// timeout or an unreadable 2xx) and must be settled against PayPal's record, never reported as a plain failure.
/// </summary>
public sealed class PayPalCallException : Exception
{
    public string Operation { get; }
    public int? HttpStatus { get; }
    public PayPalErrorInfo? Info { get; }
    public bool OutcomeUnknown { get; }
    public bool CredentialFailure { get; }

    public PayPalCallException(string operation, int? httpStatus, PayPalErrorInfo? info, bool outcomeUnknown,
        bool credentialFailure, Exception? inner)
        : base($"PayPal {operation} failed" + (httpStatus is null ? "" : $" (HTTP {httpStatus})")
               + (info?.Name is null ? "" : $": {info.Name}"), inner)
    {
        Operation = operation; HttpStatus = httpStatus; Info = info;
        OutcomeUnknown = outcomeUnknown; CredentialFailure = credentialFailure;
    }

    public bool HasIssue(params string[] fragments)
    {
        if (Info is null) return false;
        foreach (var f in fragments)
        {
            if (Info.Name?.Contains(f, StringComparison.OrdinalIgnoreCase) == true) return true;
            foreach (var i in Info.Issues)
                if (i.Contains(f, StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    }

    public string Describe() =>
        Info is null ? $"HTTP {HttpStatus}" : $"{Info.Name}{(Info.Issues.Count > 0 ? " [" + string.Join(", ", Info.Issues) + "]" : "")}";
}
