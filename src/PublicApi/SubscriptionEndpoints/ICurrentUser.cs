using System.Security.Claims;
using Microsoft.AspNetCore.Http;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Exposes the identity of the caller for the current request. The PublicApi is
/// JWT-authenticated, so the caller's identity comes from the validated token.
/// </summary>
public interface ICurrentUser
{
    /// <summary>True when the request carries an authenticated principal.</summary>
    bool IsAuthenticated { get; }

    /// <summary>
    /// A stable identifier for the caller (the user name / e-mail in eShopOnWeb).
    /// Used as the bridge to the caller's Maxio customer record. Null when anonymous.
    /// </summary>
    string? UserName { get; }

    /// <summary>
    /// The caller's identity user id, when present in the token. May be null.
    /// </summary>
    string? UserId { get; }
}

/// <summary>
/// Default <see cref="ICurrentUser"/> backed by <see cref="IHttpContextAccessor"/>.
/// </summary>
public class CurrentUser : ICurrentUser
{
    private readonly IHttpContextAccessor _httpContextAccessor;

    public CurrentUser(IHttpContextAccessor httpContextAccessor)
    {
        _httpContextAccessor = httpContextAccessor;
    }

    private ClaimsPrincipal? Principal => _httpContextAccessor.HttpContext?.User;

    public bool IsAuthenticated => Principal?.Identity?.IsAuthenticated == true;

    public string? UserName =>
        FirstNonEmpty(ClaimTypes.Name, "unique_name", "name", ClaimTypes.Email, "email");

    public string? UserId =>
        FirstNonEmpty(ClaimTypes.NameIdentifier, "nameid", "sub", ClaimTypes.PrimarySid);

    private string? FirstNonEmpty(params string[] claimTypes)
    {
        var principal = Principal;
        if (principal is null)
        {
            return null;
        }

        foreach (var claimType in claimTypes)
        {
            var value = principal.FindFirst(claimType)?.Value;
            if (!string.IsNullOrWhiteSpace(value))
            {
                return value;
            }
        }

        return null;
    }
}