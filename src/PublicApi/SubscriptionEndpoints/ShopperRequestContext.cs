using System.Security.Claims;
using System.Threading;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.PublicApi.Billing;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>Per-request services a shopper-scoped subscription endpoint needs.</summary>
public sealed record ShopperRequestContext(
    ClaimsPrincipal User,
    UserManager<ApplicationUser> UserManager,
    ISubscriptionBillingService Billing,
    CancellationToken CancellationToken);
