namespace Microsoft.eShopWeb.PublicApi.DebtEndpoints;

public class LinkSpinwheelUserRequest : DebtRequest
{
    /// <summary>The shopper's existing Spinwheel user ID.</summary>
    public string? UserId { get; set; }
}
