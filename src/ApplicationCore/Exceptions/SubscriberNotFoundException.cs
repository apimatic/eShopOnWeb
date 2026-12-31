using System;

namespace Microsoft.eShopWeb.ApplicationCore.Exceptions;

/// <summary>
/// The caller holds a valid token, but the user it was issued to no longer exists.
/// </summary>
public class SubscriberNotFoundException : Exception
{
    public SubscriberNotFoundException() : base("The authenticated user does not exist")
    {
    }
}
