using System;
using System.ComponentModel.DataAnnotations;

namespace Microsoft.eShopWeb.Infrastructure.Data;

// A dispatch fence, not a billing record. Maxio owns the outcome of the signup.
public sealed class SubscriptionSignup
{
    [MaxLength(64)]
    public string Id { get; set; } = null!;

    public long MaxioCustomerId { get; set; }

    [MaxLength(80)]
    public string MaxioReference { get; set; } = null!;

    public DateTimeOffset StartedAt { get; set; }
}
