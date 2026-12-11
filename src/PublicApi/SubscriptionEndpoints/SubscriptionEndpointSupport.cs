using System.Security.Claims;
using System.Threading.Tasks;
using BlazorShared.Models;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.Infrastructure.Identity;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

internal static class SubscriptionEndpointSupport
{
    /// <summary>The JWT carries only the user name; the eShop user id is ApplicationUser.Id.</summary>
    public static async Task<ApplicationUser?> ResolveUserAsync(ClaimsPrincipal principal, UserManager<ApplicationUser> users)
    {
        var name = principal.FindFirstValue(ClaimTypes.Name);
        return string.IsNullOrWhiteSpace(name) ? null : await users.FindByNameAsync(name);
    }

    public static IResult Error(int status, string message) =>
        Results.Json(new ErrorDetails { StatusCode = status, Message = message }, statusCode: status);

    public static IResult Map(SubscriptionServiceException ex) => ex.Kind switch
    {
        SubscriptionFailure.PlanNotOffered => Error(StatusCodes.Status400BadRequest, ex.Message),
        SubscriptionFailure.NoPlansAvailable => Error(StatusCodes.Status409Conflict, ex.Message),
        SubscriptionFailure.Rejected => Error(StatusCodes.Status422UnprocessableEntity, ex.Message),
        _ => Error(StatusCodes.Status502BadGateway, ex.Message),
    };
}
