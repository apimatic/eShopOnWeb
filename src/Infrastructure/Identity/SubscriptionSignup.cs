using System;

namespace Microsoft.eShopWeb.Infrastructure.Identity;

// A write fence, not a local copy of billing state. The primary key arbitrates
// simultaneous signups across API instances, including after a lost POST response.
internal sealed class SubscriptionSignup
{
    public string Reference { get; set; } = string.Empty;
    public DateTimeOffset StartedAt { get; set; }
}
