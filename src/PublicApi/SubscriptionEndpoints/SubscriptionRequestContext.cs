using System.Threading;
using Microsoft.eShopWeb.ApplicationCore.Entities.SubscriptionAggregate;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// What the server knows about a request: who is calling, taken from the token, and whether they are still waiting.
/// </summary>
public record SubscriptionRequestContext(Subscriber Subscriber, CancellationToken Aborted);
