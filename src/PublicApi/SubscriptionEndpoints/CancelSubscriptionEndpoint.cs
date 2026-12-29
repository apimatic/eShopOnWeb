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

/// <summary>Cancels one of the calling user's subscriptions.</summary>
public class CancelSubscriptionEndpoint : IEndpoint<IResult, CancelSubscriptionEndpoint.Request, MaxioSubscriptionService>
{
    public class Request : BaseRequest
    {
        public string UserName { get; set; } = "";
        public string SubscriptionId { get; set; } = "";
        public CancellationToken Ct { get; set; }
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId}/cancel",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (string subscriptionId, ClaimsPrincipal user, MaxioSubscriptionService service, CancellationToken ct) =>
                await HandleAsync(new Request { UserName = user.Identity?.Name ?? "", SubscriptionId = subscriptionId, Ct = ct }, service))
            .Produces<SubscriptionDetailResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public Task<IResult> HandleAsync(Request request, MaxioSubscriptionService service) =>
        SubscriptionResults.Run(async () =>
        {
            if (!int.TryParse(request.SubscriptionId, out var id))
                throw new SubscriptionFailure(404, "Subscription not found.");
            var sub = await service.CancelAsync(request.UserName, id, request.Ct);
            return Results.Ok(new SubscriptionDetailResponse(request.CorrelationId()) { Subscription = sub });
        });
}
