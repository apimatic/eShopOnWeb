using Microsoft.eShopWeb.ApplicationCore.Interfaces;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.PaymentAggregate;

/// <summary>
/// A saved card. Only the PayPal vault token and display data — never the card number, CVV, etc.
/// </summary>
public class PaymentMethod : BaseEntity, IAggregateRoot
{
    #pragma warning disable CS8618 // Required by Entity Framework
    private PaymentMethod() { }

    public PaymentMethod(string ownerId, string vaultId, string customerId, string? brand, string? lastDigits, string? expiry, string? cardholderName)
    {
        OwnerId = ownerId;
        VaultId = vaultId;
        CustomerId = customerId;
        Brand = brand;
        LastDigits = lastDigits;
        Expiry = expiry;
        CardholderName = cardholderName;
    }

    public string OwnerId { get; private set; }
    public string VaultId { get; private set; }
    public string CustomerId { get; private set; }
    public string? Brand { get; private set; }
    public string? LastDigits { get; private set; }
    public string? Expiry { get; private set; }
    public string? CardholderName { get; private set; }
}
