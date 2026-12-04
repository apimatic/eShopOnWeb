using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.PublicApi.Billing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.BillingEndpoints;
/// <summary>Subscribes the signed-in shopper to a plan (no card)</summary>
public class SubscribeEndpoint : IEndpoint
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = BillingEndpointExtensions.Scheme)] async (SubscribeRequest request, ClaimsPrincipal user, MaxioBillingService svc, CancellationToken ct) =>
                await HandleAsync(request, user, svc, ct))
            .Produces<SubscriptionDto>(StatusCodes.Status201Created)
            .WithTags("BillingEndpoints");
    }

    public async Task<IResult> HandleAsync(SubscribeRequest request, ClaimsPrincipal user, MaxioBillingService svc, CancellationToken ct)
    {
        var dto = await svc.SubscribeAsync(user.UserName(), request.PlanHandle ?? request.ProductHandle, ct);
        return Results.Created($"api/subscriptions/{dto.Id}", dto);
    }
}

