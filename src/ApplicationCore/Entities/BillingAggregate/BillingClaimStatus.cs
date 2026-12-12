namespace Microsoft.eShopWeb.ApplicationCore.Entities.BillingAggregate;

/// <summary>
/// Lifecycle of a claim taken before a write to the external billing system.
/// </summary>
public enum BillingClaimStatus
{
    /// <summary>The claim is held and the provider call is in flight (or crashed mid-flight).</summary>
    Pending = 0,

    /// <summary>The provider confirmed the write; the provider id is recorded on the claim.</summary>
    Created = 1,

    /// <summary>The provider may or may not have acted (connection failed after send). Settled by re-reading the provider.</summary>
    Unknown = 2
}
