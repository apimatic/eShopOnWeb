using System;

namespace Microsoft.eShopWeb.Infrastructure.Identity;

public sealed class MaxioWriteClaim
{
    public required string Key { get; init; }
    public DateTimeOffset StartedAt { get; init; }
    public int? MaxioId { get; set; }
}
