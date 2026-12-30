using System;
using System.ComponentModel.DataAnnotations;

namespace Microsoft.eShopWeb.Infrastructure.Billing;

// The primary key prevents multiple API instances from sending the same signup to Maxio.
public sealed class MaxioSignup
{
    [MaxLength(64)]
    public string Id { get; init; } = null!;

    [MaxLength(84)]
    public string Reference { get; init; } = null!;

    public DateTimeOffset StartedAt { get; init; }
}
