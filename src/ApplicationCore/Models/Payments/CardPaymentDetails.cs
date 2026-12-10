namespace Microsoft.eShopWeb.ApplicationCore.Models.Payments;

/// <summary>
/// Card details supplied for a one-off payment or to vault a card. These values are
/// forwarded to PayPal and are never persisted or logged.
/// </summary>
public class CardPaymentDetails
{
    public string Number { get; set; } = string.Empty;
    public string Expiry { get; set; } = string.Empty;
    public string SecurityCode { get; set; } = string.Empty;
    public string? Name { get; set; }
    public string? Street { get; set; }
    public string? City { get; set; }
    public string? State { get; set; }
    public string? Country { get; set; }
    public string? ZipCode { get; set; }
}
