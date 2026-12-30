using System;
using System.ComponentModel.DataAnnotations;

namespace Microsoft.eShopWeb.Infrastructure.Identity;

public class SubscriptionSignupAttempt
{
    [MaxLength(64)]
    public string Id { get; init; } = null!;

    [MaxLength(100)]
    public string SubscriptionReference { get; init; } = null!;

    public DateTimeOffset CreatedAt { get; init; }
}
