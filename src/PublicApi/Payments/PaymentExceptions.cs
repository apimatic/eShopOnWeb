using System;
using System.Net;

namespace Microsoft.eShopWeb.PublicApi.Payments;

/// <summary>A failure the caller should see, with the HTTP status to answer with.</summary>
public class PaymentException : Exception
{
    public PaymentException(HttpStatusCode status, string message, Exception? inner = null) : base(message, inner)
    {
        Status = status;
    }
    public HttpStatusCode Status { get; }
}

/// <summary>A failed or unanswered PayPal call, already stripped of SDK/transport types.</summary>
public class PayPalException : Exception
{
    public PayPalException(string message, int? providerStatus, string? issue, string? debugId, bool outcomeUnknown, Exception? inner = null)
        : base(message, inner)
    {
        ProviderStatus = providerStatus;
        Issue = issue;
        DebugId = debugId;
        OutcomeUnknown = outcomeUnknown;
    }

    public int? ProviderStatus { get; }
    public string? Issue { get; }
    public string? DebugId { get; }
    /// <summary>True when the write may have been carried out although no answer was read.</summary>
    public bool OutcomeUnknown { get; }

    public bool IsClientRejection => ProviderStatus is 400 or 404 or 409 or 422;
}
