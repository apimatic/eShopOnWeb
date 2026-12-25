using System.Security.Claims;
using System.Threading;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public sealed record SubscriptionEndpointCall(ClaimsPrincipal User, string RequestId, CancellationToken CancellationToken);

public sealed record SubscribeEndpointCall(
    SubscribeToPlanRequest Request,
    ClaimsPrincipal User,
    string RequestId,
    CancellationToken CancellationToken);
