namespace Microsoft.eShopWeb.ApplicationCore.Exceptions;

/// <summary>
/// The request was understood but refused, by the billing system or by a billing rule.
/// </summary>
public class BillingRejectedException : BillingException
{
    public BillingRejectedException(string message) : base(message)
    {
    }
}
