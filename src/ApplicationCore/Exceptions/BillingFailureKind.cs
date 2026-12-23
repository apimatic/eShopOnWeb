namespace Microsoft.eShopWeb.ApplicationCore.Exceptions;

public enum BillingFailureKind
{
    /// <summary>The provider refused the request as sent (validation, conflict). The caller can act on it.</summary>
    Rejected,

    /// <summary>The store's own credentials or billing configuration are wrong. Not the caller's fault.</summary>
    Misconfigured,

    /// <summary>The store's quota at the provider is spent. Not the caller's fault.</summary>
    RateLimited,

    /// <summary>The provider could not be reached or answered with a server error.</summary>
    Unavailable,

    /// <summary>The provider did not answer within the time budget.</summary>
    Timeout,

    /// <summary>The provider answered successfully but the reply could not be read.</summary>
    UnreadableResponse
}
