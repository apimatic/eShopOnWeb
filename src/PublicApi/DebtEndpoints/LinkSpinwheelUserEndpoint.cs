using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Debts;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.DebtEndpoints;

/// <summary>
/// Links the signed-in shopper to their Spinwheel user. Sending the same link again is a success.
/// </summary>
public class LinkSpinwheelUserEndpoint : IEndpoint<IResult, LinkSpinwheelUserRequest, DebtManager>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPut("api/debts/link",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (LinkSpinwheelUserRequest request, ClaimsPrincipal user, DebtManager debts, CancellationToken ct) =>
            {
                request.User = user;
                request.Aborted = ct;
                return await HandleAsync(request, debts);
            })
            .Produces<LinkSpinwheelUserResponse>()
            .Produces<DebtErrorResponse>(StatusCodes.Status400BadRequest)
            .Produces<DebtErrorResponse>(StatusCodes.Status404NotFound)
            .Produces<DebtErrorResponse>(StatusCodes.Status409Conflict)
            .WithTags(DebtEndpointSupport.Tag);
    }

    public Task<IResult> HandleAsync(LinkSpinwheelUserRequest request, DebtManager debts) =>
        DebtEndpointSupport.Run(request.User!, async shopper =>
        {
            var userId = await debts.LinkAsync(shopper, request.UserId, request.Aborted);
            return Results.Ok(new LinkSpinwheelUserResponse(request.CorrelationId()) { UserId = userId });
        });
}
