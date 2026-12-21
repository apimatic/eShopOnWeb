using System.Text.Json.Serialization;

namespace Microsoft.eShopWeb.PublicApi.DebtEndpoints;

public class UpdateDebtDetailsRequest : DebtRequest
{
    /// <summary>From the route.</summary>
    [JsonIgnore]
    public string DebtId { get; set; } = string.Empty;

    public string? AccountNumber { get; set; }
    public BillingAddressDto? BillingAddress { get; set; }

    /// <summary>Card expiry as <c>MM/YYYY</c>.</summary>
    public string? CardExpiry { get; set; }

    public DebtDetailsDto ToDetails() => new()
    {
        AccountNumber = AccountNumber,
        BillingAddress = BillingAddress,
        CardExpiry = CardExpiry,
    };
}
