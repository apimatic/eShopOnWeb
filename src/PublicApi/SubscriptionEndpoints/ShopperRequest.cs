using System.Security.Claims;
using System.Text.Json.Serialization;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Base for subscription requests made on behalf of the authenticated shopper. The identity always comes
/// from the validated JWT (its name claim) — never from the request body.
/// </summary>
public abstract class ShopperRequest : BaseRequest
{
    [JsonIgnore]
    public string UserName { get; set; } = string.Empty;

    /// <summary>Sets <see cref="UserName"/> from the token; false when the token carries no name claim.</summary>
    public bool TryBindShopper(ClaimsPrincipal user)
    {
        var name = user.Identity?.Name;
        if (string.IsNullOrWhiteSpace(name))
        {
            return false;
        }

        UserName = name;
        return true;
    }
}
