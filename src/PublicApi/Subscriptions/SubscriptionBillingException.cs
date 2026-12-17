using System;
using System.Collections.Generic;
using System.Net;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public enum SubscriptionFailureKind
{
    Validation = 0,
    Conflict = 1,
    NotFound = 2,
    ProviderRejected = 3,
    ProviderUnavailable = 4,
    Configuration = 5,
    UnknownOutcome = 6,
    Timeout = 7
}

public sealed class SubscriptionBillingException : Exception
{
    public SubscriptionFailureKind Kind { get; }
    public HttpStatusCode? ProviderStatusCode { get; }
    public IReadOnlyList<string> Errors { get; }

    public SubscriptionBillingException(
        SubscriptionFailureKind kind,
        string message,
        HttpStatusCode? providerStatusCode = null,
        IReadOnlyList<string>? errors = null,
        Exception? innerException = null)
        : base(message, innerException)
    {
        Kind = kind;
        ProviderStatusCode = providerStatusCode;
        Errors = errors ?? Array.Empty<string>();
    }
}
