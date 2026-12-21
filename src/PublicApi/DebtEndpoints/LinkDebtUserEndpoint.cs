using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.DebtEndpoints;

/// <summary>
/// Links the signed-in shopper to their (already connected) Spinwheel user
/// </summary>
public class LinkDebtUserEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPut("api/debts/link",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (LinkRequestBody request, System.Security.Claims.ClaimsPrincipal user, HttpContext http, DebtLinkStore store, SpinwheelDebtService debts) =>
            {
                return await DebtEndpointSupport.RunAsync(async ct =>
                {
                    var shopper = DebtEndpointSupport.Shopper(user) ?? throw new DebtApiException(401, "The token does not identify a shopper.");
                    var userId = request.UserId?.Trim();
                    if (string.IsNullOrEmpty(userId))
                        throw new DebtApiException(400, "userId is required.");

                    // A repeat of the stored link answers success without asking Spinwheel again.
                    if (await store.GetLinkedUserIdAsync(shopper) != userId)
                    {
                        await debts.EnsureUserExistsAsync(userId, ct); // 404 when Spinwheel does not know it
                        await store.LinkAsync(shopper, userId, ct);
                    }
                    return Results.Ok(new { userId });
                }, http, DebtEndpointSupport.ReadBudget, write: false);
            })
            .Produces(200)
            .WithTags("DebtEndpoints");
    }
}
