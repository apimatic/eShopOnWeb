using System.Security.Claims;
using Microsoft.eShopWeb.ApplicationCore.Billing;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Per-request billing context: the authenticated caller (from the JWT) together with the
/// billing service. Carried as the endpoint's dependency so endpoints can act on behalf of
/// the caller while keeping the MinimalApi.Endpoint handler contract.
/// </summary>
public sealed class SubscriptionRequestContext
{
    public SubscriptionRequestContext(ClaimsPrincipal user, IMaxioBillingService billingService)
    {
        User = user;
        BillingService = billingService;
    }

    public ClaimsPrincipal User { get; }

    public IMaxioBillingService BillingService { get; }

    /// <summary>
    /// The caller as a Maxio customer identity, or null when the token carries no user name.
    /// </summary>
    public MaxioCustomerIdentity? Identity => CurrentUserBillingIdentity.Resolve(User);
}