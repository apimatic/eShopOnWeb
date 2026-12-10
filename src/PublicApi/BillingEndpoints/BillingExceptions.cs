using System;

namespace Microsoft.eShopWeb.PublicApi.BillingEndpoints;

/// <summary>A request the app cannot carry out: answered with this status and reason.</summary>
public class BillingException : Exception
{
    public int Status { get; }
    public BillingException(int status, string reason, Exception? inner = null) : base(reason, inner) { Status = status; }
}

/// <summary>A write whose connection failed after Maxio may have acted.</summary>
public sealed class OutcomeUnknownException : BillingException
{
    public OutcomeUnknownException(string reason, Exception? inner = null) : base(504, reason, inner) { }
}
