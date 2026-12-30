using System.Security.Claims;
using System.Text.Json.Serialization;
using System.Threading;
using Microsoft.eShopWeb.ApplicationCore.Billing;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Base for subscription requests: carries the authenticated caller (always taken from the JWT, never from
/// the request body) and the request's cancellation token.
/// </summary>
public abstract class SubscriptionCallerRequest : BaseRequest
{
    [JsonIgnore]
    public BillingCustomerIdentity? Caller { get; private set; }

    [JsonIgnore]
    public CancellationToken CancellationToken { get; private set; }

    /// <summary>Binds the caller from the token's name claim (the eShopOnWeb user name).</summary>
    public void BindCaller(ClaimsPrincipal user, CancellationToken cancellationToken)
    {
        var userName = user.Identity?.IsAuthenticated == true ? user.Identity.Name : null;
        Caller = string.IsNullOrWhiteSpace(userName) ? null : new BillingCustomerIdentity(userName);
        CancellationToken = cancellationToken;
    }
}
