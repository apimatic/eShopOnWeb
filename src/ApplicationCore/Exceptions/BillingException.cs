using System;

namespace Microsoft.eShopWeb.ApplicationCore.Exceptions;

public enum BillingFailure
{
    /// <summary>The billing system understood the request and refused it.</summary>
    Rejected,

    /// <summary>The billing system could not be reached or could not answer. Retrying may help.</summary>
    Unavailable,

    /// <summary>The integration is missing settings or has wrong ones. Retrying will not help.</summary>
    Misconfigured
}

/// <summary>
/// A billing operation failed. The message is safe to show to the caller.
/// </summary>
public class BillingException : Exception
{
    public BillingException(BillingFailure failure, string message, Exception? innerException = null)
        : base(message, innerException)
    {
        Failure = failure;
    }

    public BillingFailure Failure { get; }
}

public class DuplicateBillingReferenceException : BillingException
{
    public DuplicateBillingReferenceException(string reference)
        : base(BillingFailure.Rejected, "The billing reference is already in use.")
    {
        Reference = reference;
    }

    public string Reference { get; }
}
