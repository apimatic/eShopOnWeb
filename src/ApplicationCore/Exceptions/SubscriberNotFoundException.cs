using System;

namespace Microsoft.eShopWeb.ApplicationCore.Exceptions;

/// <summary>
/// The caller's token is valid, but the user it names no longer has an account.
/// </summary>
public class SubscriberNotFoundException : Exception
{
    public SubscriberNotFoundException() : base("The authenticated user no longer exists")
    {
    }
}
