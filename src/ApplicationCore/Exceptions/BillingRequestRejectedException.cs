using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.ApplicationCore.Exceptions;

/// <summary>
/// The billing system understood the request but refused it. The message is safe to show to the caller.
/// </summary>
public class BillingRequestRejectedException : Exception
{
    public BillingRequestRejectedException(params string[] errors) : base(string.Join(" ", errors))
    {
        Errors = errors;
    }

    public IReadOnlyList<string> Errors { get; }
}

/// <summary>
/// The reference supplied for a new record already belongs to another one, i.e. it was already created.
/// </summary>
public class BillingReferenceTakenException : BillingRequestRejectedException
{
    public BillingReferenceTakenException(params string[] errors) : base(errors)
    {
    }
}
