using System;
using System.Security.Claims;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.DebtEndpoints;

public class LinkSpinwheelUserRequest : BaseRequest
{
    /// <summary>The shopper's Spinwheel user ID.</summary>
    public string? UserId { get; set; }

    [JsonIgnore] public string BuyerId { get; set; } = string.Empty;
    [JsonIgnore] public CancellationToken CancellationToken { get; set; }
}

public class LinkSpinwheelUserResponse : BaseResponse
{
    public LinkSpinwheelUserResponse(Guid correlationId) : base(correlationId) { }
    public LinkSpinwheelUserResponse() { }

    public string UserId { get; set; } = string.Empty;
    public DateTimeOffset LinkedOn { get; set; }
}

/// <summary>
/// Links the signed-in shopper to their Spinwheel user. Sending the same userId again succeeds (safe to retry).
/// </summary>
public class LinkSpinwheelUserEndpoint : IEndpoint<IResult, LinkSpinwheelUserRequest, DebtService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPut("api/debts/link",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (LinkSpinwheelUserRequest request, ClaimsPrincipal user, DebtService debtService, CancellationToken cancellationToken) =>
                await DebtEndpointSupport.RunAsync(user, async buyerId =>
                {
                    request.BuyerId = buyerId;
                    request.CancellationToken = cancellationToken;
                    return await HandleAsync(request, debtService);
                }))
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
            LinkedOn = link.LinkedOn
        });
    }
}
