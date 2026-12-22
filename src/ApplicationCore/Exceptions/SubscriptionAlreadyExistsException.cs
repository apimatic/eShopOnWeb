using System;

namespace Microsoft.eShopWeb.ApplicationCore.Exceptions;

/// <summary>
/// Thrown when creating a Maxio subscription fails because the subscription reference (or a
/// uniqueness token) was already used — e.g. a concurrent/duplicate request won the race. The
/// caller recovers by reading the existing subscription back by reference.
/// </summary>
public class SubscriptionAlreadyExistsException : Exception
{
    public SubscriptionAlreadyExistsException(string reference)
        : base($"A subscription with reference '{reference}' already exists in Maxio.")
    {
        Reference = reference;
    }

    public string Reference { get; }
}