using System;
using System.Linq;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>Subscribes the caller to a plan (idempotent per user + plan).</summary>
public class CreateSubscriptionEndpoint : IEndpoint<IResult, SubscribeRequest, IMaxioSubscriptionService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (ClaimsPrincipal user, PlanHandleBody body, IMaxioSubscriptionService service, CancellationToken ct) =>
            {
                return await HandleAsync(new SubscribeRequest { UserName = user.UserNameOf(), PlanHandle = body.Resolved, Ct = ct }, service);
            })
            .Produces<SubscriptionResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(SubscribeRequest request, IMaxioSubscriptionService service)
    {
        var (dto, created) = await service.SubscribeAsync(request.UserName, request.PlanHandle, request.Ct);
        var response = new SubscriptionResponse(request.CorrelationId(), dto);
        return created ? Results.Created($"api/my-subscriptions", response) : Results.Ok(response);
    }
}
