using System.Text.Json.Serialization;

namespace Microsoft.eShopWeb.Infrastructure.Maxio.Models;

// The Billing API wraps single objects in a one-key envelope ({"subscription": {...}}) and
// returns list endpoints as a bare JSON array of such envelopes ([{"product": {...}}, ...]).

/// <summary>Envelope for a single product response.</summary>
internal class MaxioProductEnvelope
{
    [JsonPropertyName("product")]
    public MaxioProduct? Product { get; set; }
}

/// <summary>Envelope for a single customer response.</summary>
internal class MaxioCustomerEnvelope
{
    [JsonPropertyName("customer")]
    public MaxioCustomer? Customer { get; set; }
}

/// <summary>Envelope for a single subscription response.</summary>
internal class MaxioSubscriptionEnvelope
{
    [JsonPropertyName("subscription")]
    public MaxioSubscription? Subscription { get; set; }
}