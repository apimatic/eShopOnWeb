using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.ApplicationCore.Exceptions;

/// <summary>Base for failures of the external billing system. Messages are safe to show to the caller.</summary>
public abstract class BillingException : Exception
{
    protected BillingException(string message, Exception? innerException = null) : base(message, innerException) { }
}

/// <summary>The billing system could not be used: unreachable, throttling, failing or misconfigured.</summary>
public class BillingUnavailableException : BillingException
{
    public BillingUnavailableException(string message = "The billing service is currently unavailable. Please try again later.", Exception? innerException = null)
        : base(message, innerException) { }
}

/// <summary>A write was sent but no usable answer came back, so it may or may not have been applied.</summary>
public class BillingOutcomeUnknownException : BillingUnavailableException
{
    public BillingOutcomeUnknownException(Exception? innerException = null)
        : base("The billing service did not confirm the request. It is safe to try again.", innerException) { }
}

/// <summary>The billing system has already received an identical request, whose outcome it does not report.</summary>
public class BillingConflictException : BillingException
{
    public BillingConflictException(string message = "An identical request is already being processed. Please try again shortly.")
        : base(message) { }
}

/// <summary>The billing system understood the request and refused it.</summary>
public class BillingRejectedException : BillingException
{
    public BillingRejectedException(IReadOnlyCollection<string> errors)
        : base(errors.Count > 0 ? string.Join(" ", errors) : "The billing service rejected the request.") { }

    public BillingRejectedException(string error) : this(new[] { error }) { }
}
