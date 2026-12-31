using System;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

/// <summary>
/// A request may or may not have taken effect at Maxio: it timed out, failed in transit, hit a server
/// error, or was refused because its uniqueness token had already been received.
/// </summary>
internal class MaxioOutcomeUnknownException : BillingUnavailableException
{
    public MaxioOutcomeUnknownException(Exception? innerException = null) : base(innerException)
    {
    }
}
