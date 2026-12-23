using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.eShopWeb.ApplicationCore.Billing;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>Turns the authenticated caller (the JWT's identity) into the shopper billing acts for.</summary>
public interface ISubscriberResolver
{
    /// <summary>Returns null when the token does not identify a user this store knows.</summary>
    Task<Subscriber?> ResolveAsync(ClaimsPrincipal user);
}
