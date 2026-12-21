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

/// <summary>
/// Subscribes the authenticated caller to a plan (idempotent per user and plan)
/// </summary>
/// <summary>Request, caller identity and cancellation token for one subscribe call.</summary>
public record CreateSubscriptionCall(CreateSubscriptionRequest Request, ClaimsPrincipal User, CancellationToken Ct);

public class CreateSubscriptionEndpoint : IEndpoint<IResult, CreateSubscriptionCall, MaxioSubscriptionService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (CreateSubscriptionRequest request, ClaimsPrincipal user, MaxioSubscriptionService service, CancellationToken ct) =>
                await HandleAsync(new CreateSubscriptionCall(request, user, ct), service))
            .Produces<CreateSubscriptionResponse>(201)
            .Produces<CreateSubscriptionResponse>(200)
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(CreateSubscriptionCall call, MaxioSubscriptionService service)
    {
        var (request, user, ct) = call;
        var userName = user.FindFirstValue(ClaimTypes.Name);
        if (string.IsNullOrWhiteSpace(userName)) return Results.Unauthorized();
        if (string.IsNullOrWhiteSpace(request?.PlanHandle))
            return Results.BadRequest(new SubscriptionErrorResponse { StatusCode = 400, Message = "planHandle is required." });

        try
        {
            var result = await service.SubscribeAsync(userName, request.PlanHandle.Trim(), ct);
            var response = new CreateSubscriptionResponse(request.CorrelationId()) { Subscription = result.Subscription };
            return result.Created
                ? Results.Created("api/my-subscriptions", response)
                : Results.Ok(response);
        }
        catch (MaxioServiceException ex)
        {
            return SubscriptionEndpointHelper.ToResult(ex);
        }
    }
}
