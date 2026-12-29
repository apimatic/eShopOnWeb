using System;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

public enum SubscriptionFailure { BadRequest, NotFound, Conflict, Unprocessable, Unavailable, Timeout }

/// <summary>Caller-safe failure produced at the Maxio boundary; carries no SDK details.</summary>
public class SubscriptionException : Exception
{
    public SubscriptionFailure Kind { get; }

    public SubscriptionException(SubscriptionFailure kind, string message, Exception? inner = null)
        : base(message, inner)
    {
        Kind = kind;
    }
}
