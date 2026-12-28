using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Subscribes the authenticated user to a plan (idempotent: repeats return the same subscription)
/// </summary>
public class SubscribeEndpoint : IEndpoint<IResult, SubscriptionRequest, ISubscriptionService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (HttpContext http, SubscribeBody body, ISubscriptionService service) =>
            {
                var request = new SubscriptionRequest { UserName = SubscriptionResults.UserName(http.User), PlanHandle = body?.PlanHandle };
                return await SubscriptionResults.Handle(http, () => HandleAsync(request, service, http.RequestAborted));
            })
            .Produces<SubscriptionResultResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public Task<IResult> HandleAsync(SubscriptionRequest request, ISubscriptionService service) =>
        HandleAsync(request, service, CancellationToken.None);

    public async Task<IResult> HandleAsync(SubscriptionRequest request, ISubscriptionService service, CancellationToken ct)
    {
        var dto = await service.SubscribeAsync(request.UserName, request.PlanHandle ?? "", ct);
        return Results.Ok(new SubscriptionResultResponse(request.CorrelationId()) { Subscription = dto });
    }
}
