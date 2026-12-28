using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;

namespace Microsoft.eShopWeb.PublicApi.Payments;

/// <summary>A PayPal call that did not succeed. <see cref="OutcomeUnknown"/> is true when PayPal may still have acted.</summary>
public sealed class ProviderFailure : PaymentException
{
    public int? ProviderStatus { get; }
    public string? ProviderName { get; }
    public string? DebugId { get; }
    public IReadOnlyList<string> Issues { get; }
    public bool OutcomeUnknown { get; }

    public ProviderFailure(string operation, int? providerStatus, string? name, string? message, string? debugId,
        IReadOnlyList<string>? issues, bool outcomeUnknown, Exception? inner = null)
        : base(MapStatus(providerStatus, outcomeUnknown), outcomeUnknown ? "PAYPAL_OUTCOME_UNKNOWN" : "PAYPAL_REJECTED",
            Describe(operation, providerStatus, name, message, issues, outcomeUnknown), inner)
    {
        ProviderStatus = providerStatus;
        ProviderName = name;
        DebugId = debugId;
        Issues = issues ?? Array.Empty<string>();
        OutcomeUnknown = outcomeUnknown;
    }

    public bool HasIssue(string issue) =>
        Issues.Any(i => string.Equals(i, issue, StringComparison.OrdinalIgnoreCase));

    public bool IsNotFound => ProviderStatus == 404;

    private static HttpStatusCode MapStatus(int? s, bool unknown)
    {
        if (unknown) return HttpStatusCode.BadGateway;
        // 401/403/429/5xx are about OUR credentials, quota or PayPal itself, not the caller's request.
        if (s is null or 401 or 403 or 429 or >= 500) return HttpStatusCode.BadGateway;
        return HttpStatusCode.UnprocessableEntity;
    }

    private static string Describe(string op, int? status, string? name, string? message, IReadOnlyList<string>? issues, bool unknown)
    {
        if (unknown)
            return $"PayPal did not answer {op} in time or the response could not be read; the outcome is unknown. Repeat the same request to settle it.";
        if (status is null or 401 or 403 or 429 or >= 500)
            return $"PayPal is unavailable for {op} right now (provider status {status?.ToString() ?? "n/a"}). Try again later.";
        var issue = issues is { Count: > 0 } ? string.Join(", ", issues) : name;
        return $"PayPal rejected {op}: {issue}{(string.IsNullOrWhiteSpace(message) ? "" : " - " + message)}";
    }
}
