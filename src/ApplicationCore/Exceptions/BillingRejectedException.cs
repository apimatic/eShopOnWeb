using System;

namespace Microsoft.eShopWeb.ApplicationCore.Exceptions;

/// <summary>
/// The billing provider understood the request but refused it. Retrying it unchanged will not help.
/// </summary>
public class BillingRejectedException : Exception
{
    public BillingRejectedException(string message, bool isReferenceTaken = false) : base(message)
    {
        IsReferenceTaken = isReferenceTaken;
    }

    /// <summary>The record already exists, i.e. an earlier or concurrent request created it.</summary>
    public bool IsReferenceTaken { get; }
}
