using System;

namespace Microsoft.eShopWeb.Infrastructure.Identity;

public sealed class SubscriptionSignupIntent
{
    public const int KeyMaxLength = 128;

    public required string Key { get; init; }
    public DateTimeOffset ReservedAtUtc { get; init; }
}
