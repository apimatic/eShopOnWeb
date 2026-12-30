namespace Microsoft.eShopWeb.ApplicationCore.Billing;

/// <summary>
/// Caller-meaningful categories of billing failures. Each maps to one HTTP status at the API boundary.
/// </summary>
public enum BillingFailureKind
{
    /// <summary>The request itself is invalid (for example an unknown plan handle).</summary>
    InvalidRequest,

    /// <summary>The referenced subscription does not exist or does not belong to the caller.</summary>
    NotFound,

    /// <summary>The subscription's current state does not allow the requested change.</summary>
    Conflict,

    /// <summary>The billing system refused the request for a business reason it reported.</summary>
    Rejected,

    /// <summary>The billing system failed, was unreachable, or answered in a way that could not be read.</summary>
    ProviderUnavailable,

    /// <summary>A write may or may not have taken effect, and a follow-up read could not confirm it.</summary>
    OutcomeUnknown,

    /// <summary>The billing system did not answer within the time budget.</summary>
    Timeout,

    /// <summary>The integration is misconfigured (credentials, site, or catalog settings).</summary>
    Configuration,
}
