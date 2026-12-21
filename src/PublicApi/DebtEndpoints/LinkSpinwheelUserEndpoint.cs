using System;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.DebtEndpoints;

public class LinkSpinwheelUserBody
{
    public string? UserId { get; set; }
}

public class LinkSpinwheelUserRequest : DebtRequestBase
{
    public LinkSpinwheelUserRequest(string buyerId, string? userId, CancellationToken cancellationToken)
        : base(buyerId, cancellationToken)
    {
        UserId = userId;
    }

    public string? UserId { get; }
}

public class LinkSpinwheelUserResponse : BaseResponse
{
    public LinkSpinwheelUserResponse(Guid correlationId) : base(correlationId) { }

    public string UserId { get; set; } = string.Empty;
    public DateTime LinkedOnUtc { get; set; }
}

/// <summary>
/// Links the signed-in shopper to their Spinwheel user. Safe to repeat with the same userId.
/// </summary>
public class LinkSpinwheelUserEndpoint : IEndpoint<IResult, LinkSpinwheelUserRequest, DebtService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPut("api/debts/link",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (HttpRequest httpRequest, ClaimsPrincipal user, DebtService debtService, CancellationToken cancellationToken) =>
            {
                var buyerId = DebtEndpointSupport.BuyerId(user);
                if (buyerId is null)
                {
                    return DebtEndpointSupport.Unauthorized();
                }

                return await DebtEndpointSupport.RunAsync(async () =>
                {
                    var body = await DebtEndpointSupport.ReadBodyAsync<LinkSpinwheelUserBody>(httpRequest, cancellationToken);
                    return await HandleAsync(new LinkSpinwheelUserRequest(buyerId, body.UserId, cancellationToken), debtService);
                });
            })
            .Accepts<LinkSpinwheelUserBody>("application/json")
            .Produces<LinkSpinwheelUserResponse>()
            .Produces<DebtErrorResponse>(StatusCodes.Status400BadRequest)
            .Produces<DebtErrorResponse>(StatusCodes.Status404NotFound)
            .Produces<DebtErrorResponse>(StatusCodes.Status409Conflict)
            .WithTags(DebtEndpointSupport.Tag);
    }

    public async Task<IResult> HandleAsync(LinkSpinwheelUserRequest request, DebtService debtService)
    {
        var link = await debtService.LinkAsync(request.BuyerId, request.UserId, request.CancellationToken);
        return Results.Ok(new LinkSpinwheelUserResponse(request.CorrelationId())
        {
            UserId = link.SpinwheelUserId,
            LinkedOnUtc = link.LinkedOnUtc
        });
    }
}
