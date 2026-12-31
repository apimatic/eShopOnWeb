using System;

namespace Microsoft.eShopWeb.ApplicationCore.Exceptions;

/// <summary>
/// The caller presented a valid token, but it does not identify an existing user.
/// </summary>
public class SubscriberNotFoundException : Exception
{
    public SubscriberNotFoundException() : base("The current user could not be found")
    {
    }
}
