namespace Microsoft.eShopWeb.Infrastructure.Identity;

// A durable reservation, not a copy of provider billing state.
public sealed class BillingEnrollment(string reference)
{
    public string Reference { get; private set; } = reference;
}
