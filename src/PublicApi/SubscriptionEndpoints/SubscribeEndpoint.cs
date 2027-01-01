using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Maxio;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public record PlanHandleBody(string? PlanHandle);

public class SubscribeRequest : BaseRequest
{
    public string? UserName { get; init; }
    public string? PlanHandle { get; init; }
    public CancellationToken Cancellation { get; init; }
}

/// <summary>Subscribes the caller to a plan</summary>
public class SubscribeEndpoint : IEndpoint<IResult, SubscribeRequest, ISubscriptionService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (ClaimsPrincipal user, PlanHandleBody body, ISubscriptionService service, CancellationToken ct) =>
                await HandleAsync(new SubscribeRequest { UserName = user.Identity?.Name, PlanHandle = body.PlanHandle, Cancellation = ct }, service))
            .Produces<SubscriptionDto>(StatusCodes.Status201Created)
            .Produces<SubscriptionDto>()
            .WithTags("SubscriptionEndpoints");
    }

    public Task<IResult> HandleAsync(SubscribeRequest request, ISubscriptionService service) =>
        SubscriptionResults.RunAsync(async () =>
        {
            var result = await service.SubscribeAsync(request.UserName!, request.PlanHandle, request.Cancellation);
            return result.Created
                ? Results.Created($"api/my-subscriptions", result.Subscription)
                : Results.Ok(result.Subscription);
        });
}
