using System.Text.Json.Serialization;

namespace Microsoft.eShopWeb.PublicApi.DebtEndpoints;

public class SaveDebtDetailsRequest : DebtRequest
{
    /// <summary>From the route.</summary>
    [JsonIgnore]
    public string DebtId { get; set; } = string.Empty;

    public string? AccountNumber { get; set; }
    public BillingAddressInput? BillingAddress { get; set; }

    /// <summary><c>MM/YYYY</c>.</summary>
    public string? CardExpiry { get; set; }

    public DebtDetailsInput Details() => new()
    {
        AccountNumber = AccountNumber,
        BillingAddress = BillingAddress,
        CardExpiry = CardExpiry,
    };
}
