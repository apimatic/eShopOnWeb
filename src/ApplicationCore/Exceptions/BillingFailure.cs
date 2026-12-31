namespace Microsoft.eShopWeb.ApplicationCore.Exceptions;

public enum BillingFailure
{
    /// <summary>The requested plan is not one this shop offers.</summary>
    PlanNotFound,

    /// <summary>The request was understood and refused; sending it again unchanged will not help.</summary>
    Rejected,

    /// <summary>The same operation is already being processed for this shopper.</summary>
    InProgress,

    /// <summary>Our credentials or settings for the provider are wrong; the caller cannot fix this.</summary>
    Misconfigured,

    /// <summary>The provider could not be reached, or did not give a usable answer. Nothing was changed.</summary>
    Unavailable,

    /// <summary>A write was sent and its result never arrived: it may or may not have happened.</summary>
    OutcomeUnknown
}
