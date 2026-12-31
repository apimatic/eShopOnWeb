namespace Microsoft.eShopWeb.ApplicationCore.Subscriptions;

/// <summary>Something that exists at the billing provider under the provider's own id.</summary>
public interface IBillingRecord
{
    int Id { get; }
}
