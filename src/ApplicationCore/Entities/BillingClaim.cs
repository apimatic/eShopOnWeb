using Microsoft.eShopWeb.ApplicationCore.Interfaces;

namespace Microsoft.eShopWeb.ApplicationCore.Entities;

/// <summary>
/// A claim taken before a billing write is sent to Maxio. The primary key (<see cref="Key"/>) makes the
/// store refuse a second concurrent claim for the same operation.
/// </summary>
public class BillingClaim : IAggregateRoot
{
    public string Key { get; private set; }
    public string? Reference { get; private set; }
    public string? ResultId { get; private set; }

    public BillingClaim(string key, string? reference)
    {
        Key = key;
        Reference = reference;
    }

    public void Complete(string resultId) => ResultId = resultId;
}
