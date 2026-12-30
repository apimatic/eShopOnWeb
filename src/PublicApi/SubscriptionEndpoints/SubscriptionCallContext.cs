using System.Security.Claims;
using System.Threading;
using Microsoft.eShopWeb.PublicApi.Billing;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Per-request dependencies shared by the subscription endpoints, bound with <c>[AsParameters]</c>:
/// the JWT caller, the resolver that maps them to their billing identity, the billing service, and the
/// request-aborted token.
/// </summary>
public record SubscriptionCallContext(
    ClaimsPrincipal User,
    IBillingAccountResolver AccountResolver,
    ISubscriptionBillingService Billing,
    CancellationToken CancellationToken);
