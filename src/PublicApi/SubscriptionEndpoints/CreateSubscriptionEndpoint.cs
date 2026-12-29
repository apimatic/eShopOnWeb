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

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>Subscribes the calling user to a plan.</summary>
public class CreateSubscriptionEndpoint : IEndpoint<IResult, CreateSubscriptionEndpoint.Request, MaxioSubscriptionService>
{
    public class Request : BaseRequest
    {
        public string UserName { get; set; } = "";
        public string? PlanHandle { get; set; }
        public CancellationToken Ct { get; set; }
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (PlanHandleRequest body, ClaimsPrincipal user, MaxioSubscriptionService service, CancellationToken ct) =>
                await HandleAsync(new Request { UserName = user.Identity?.Name ?? "", PlanHandle = body?.PlanHandle, Ct = ct }, service))
            .Produces<SubscriptionDetailResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public Task<IResult> HandleAsync(Request request, MaxioSubscriptionService service) =>
        SubscriptionResults.Run(async () =>
        {
            var sub = await service.SubscribeAsync(request.UserName, request.PlanHandle, request.Ct);
            return Results.Ok(new SubscriptionDetailResponse(request.CorrelationId()) { Subscription = sub });
        });
}
