namespace Microsoft.eShopWeb.Infrastructure.Identity;

// The row is reserved before a request can create a subscription. It is also
// the durable correlation record used to reconcile an uncertain response.
public class SubscriptionAttempt
{
    public string UserId { get; set; } = null!;
    public string ProductHandle { get; set; } = null!;
    public string Reference { get; set; } = null!;
}
