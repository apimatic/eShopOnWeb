using System.Net;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.DebtEndpoints.Spinwheel;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.DebtEndpoints;

/// <summary>
/// Links the signed-in shopper to their Spinwheel user. A shopper does this once; every other
/// debt endpoint then operates on the linked user's debts.
/// </summary>
public class LinkUserEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPut("api/debts/link",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            async (LinkUserRequest request, ClaimsPrincipal user, DebtService svc,
                ILinkedUserStore store, CancellationToken ct) =>
                await HandleAsync(request, user, svc, store, ct))
            .Produces<LinkUserResponse>()
            .WithTags("DebtEndpoints");
    }

    private static async Task<IResult> HandleAsync(LinkUserRequest request, ClaimsPrincipal user,
        DebtService svc, ILinkedUserStore store, CancellationToken ct)
    {
        var shopper = DebtApiHelpers.GetShopper(user);
        if (string.IsNullOrEmpty(shopper))
            return DebtApiHelpers.Problem((int)HttpStatusCode.Unauthorized, "You must be signed in.");

        var userId = request.UserId?.Trim();
        if (string.IsNullOrEmpty(userId))
            return DebtApiHelpers.Problem((int)HttpStatusCode.BadRequest, "A Spinwheel userId is required.");

        try
        {
            // Confirm Spinwheel recognises the ID before linking it, so a typo is caught here.
            await svc.EnsureUserExistsAsync(userId, ct);
        }
        catch (SpinwheelException ex) when (ex.UpstreamStatusCode == (int)HttpStatusCode.NotFound)
        {
            return DebtApiHelpers.Problem((int)HttpStatusCode.BadRequest,
                "Spinwheel does not recognise that userId.");
        }
        catch (SpinwheelException ex)
        {
            return DebtApiHelpers.FromSpinwheel(ex);
        }

        store.Link(shopper, userId);
        return Results.Ok(new LinkUserResponse { UserId = userId });
    }
}
