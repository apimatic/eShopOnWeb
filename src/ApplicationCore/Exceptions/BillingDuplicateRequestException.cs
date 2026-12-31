namespace Microsoft.eShopWeb.ApplicationCore.Exceptions;

/// <summary>
/// The billing system has already received a request with the same idempotency key.
/// The outcome of that earlier request is not known from this response.
/// </summary>
public class BillingDuplicateRequestException : BillingException
{
    public BillingDuplicateRequestException() : base("This billing request has already been submitted.")
    {
    }
}
