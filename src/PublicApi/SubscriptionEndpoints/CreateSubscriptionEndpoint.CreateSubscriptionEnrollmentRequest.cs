namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Internal enrollment request built by the endpoint from the request body plus the
/// authenticated caller's identity. Never bound directly from user input.
/// </summary>
public class CreateSubscriptionEnrollmentRequest : BaseRequest
{
    public CreateSubscriptionEnrollmentRequest(
        string? planHandle,
        string customerReference,
        string customerEmail,
        string customerFirstName,
        string customerLastName)
    {
        PlanHandle = planHandle ?? string.Empty;
        CustomerReference = customerReference;
        CustomerEmail = customerEmail;
        CustomerFirstName = customerFirstName;
        CustomerLastName = customerLastName;
    }

    public string PlanHandle { get; }
    public string CustomerReference { get; }
    public string CustomerEmail { get; }
    public string CustomerFirstName { get; }
    public string CustomerLastName { get; }
}