namespace Microsoft.eShopWeb.ApplicationCore.Exceptions;

/// <summary>
/// The billing system understood the request and refused it. Nothing was created.
/// </summary>
public class BillingRejectedException : BillingException
{
    public BillingRejectedException(string message, bool isDuplicateReference = false) : base(message)
    {
        IsDuplicateReference = isDuplicateReference;
    }

    /// <summary>
    /// True when the refusal was because another record already holds the reference we supplied.
    /// </summary>
    public bool IsDuplicateReference { get; }
}
