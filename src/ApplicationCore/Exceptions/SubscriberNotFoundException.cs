using System;

namespace Microsoft.eShopWeb.ApplicationCore.Exceptions;

/// <summary>The authenticated identity does not (or no longer does) correspond to an eShopOnWeb user.</summary>
public class SubscriberNotFoundException : Exception
{
    public SubscriberNotFoundException() : base("The authenticated user no longer exists")
    {
    }
}
