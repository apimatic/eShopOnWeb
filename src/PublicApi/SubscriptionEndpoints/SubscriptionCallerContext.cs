using System.Security.Claims;
using System.Threading;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Identity;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// The per-request inputs every subscription endpoint needs, bound with <c>[AsParameters]</c>:
/// the caller's JWT principal, the identity store, the billing service and the request-abort token.
/// </summary>
public class SubscriptionCallerContext
{
    public ClaimsPrincipal User { get; set; } = default!;

    [FromServices]
    public UserManager<ApplicationUser> UserManager { get; set; } = default!;

    [FromServices]
    public ISubscriptionBillingService Billing { get; set; } = default!;

    public CancellationToken CancellationToken { get; set; }
}
