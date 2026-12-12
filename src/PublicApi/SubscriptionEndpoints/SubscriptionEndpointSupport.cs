using System;
using System.Collections.Generic;
using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.PublicApi.Billing;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>Error body returned by the subscription endpoints.</summary>
public class BillingErrorResponse : BaseResponse
{
    public BillingErrorResponse(Guid correlationId) : base(correlationId)
    {
    }

    public BillingErrorResponse()
    {
    }

    public Guid RequestCorrelationId => CorrelationId();
    public int StatusCode { get; set; }
    public string Message { get; set; } = string.Empty;
    public IReadOnlyList<string> Errors { get; set; } = Array.Empty<string>();
}

internal static class SubscriptionEndpointSupport
{
    public const string Tag = "SubscriptionEndpoints";

    /// <summary>
    /// The eShopOnWeb user behind the JWT. The token carries the user name only; the e-mail comes from
    /// Identity. Null when the token names no existing user.
    /// </summary>
    public static async Task<BillingUser?> ResolveUserAsync(ClaimsPrincipal principal, UserManager<ApplicationUser> userManager)
    {
        var userName = principal.Identity?.Name;
        if (string.IsNullOrWhiteSpace(userName))
        {
            return null;
        }

        var user = await userManager.FindByNameAsync(userName);
        if (user is null)
        {
            return null;
        }

        return new BillingUser(user.UserName ?? userName, user.Email ?? userName);
    }

    public static IResult Error(Guid correlationId, int statusCode, string message, IReadOnlyList<string>? errors = null) =>
        Results.Json(new BillingErrorResponse(correlationId)
        {
            StatusCode = statusCode,
            Message = message,
            Errors = errors ?? Array.Empty<string>(),
        }, statusCode: statusCode);

    public static IResult Error(Guid correlationId, BillingException ex) =>
        Error(correlationId, ex.StatusCode, ex.Message, ex.Errors);
}
