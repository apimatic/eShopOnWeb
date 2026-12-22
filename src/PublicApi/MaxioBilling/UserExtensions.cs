using System.Security.Claims;

namespace Microsoft.eShopWeb.PublicApi.MaxioBilling;

/// <summary>
/// Reads the authenticated eShopOnWeb account identifier from the caller's claims
/// principal. The PublicApi issues JWTs whose name claim carries the user's account
/// identifier; both the long (ClaimTypes.Name) and short ("unique_name") forms of the
/// claim are accepted, as is the principal's resolved identity name.
/// </summary>
public static class UserExtensions
{
    public static string? GetUserName(this ClaimsPrincipal principal)
    {
        var name = principal.FindFirst(ClaimTypes.Name)?.Value
            ?? principal.FindFirst("unique_name")?.Value
            ?? principal.Identity?.Name;

        return string.IsNullOrWhiteSpace(name) ? null : name;
    }
}