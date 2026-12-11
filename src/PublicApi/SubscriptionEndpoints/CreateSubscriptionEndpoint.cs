using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Subscribes the authenticated user to a plan
/// </summary>
public class CreateSubscriptionEndpoint : IEndpoint<IResult, CreateSubscriptionRequest, ISubscriptionService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (CreateSubscriptionRequest request, ISubscriptionService service, HttpContext http) =>
            {
                // The caller's identity comes from the token, never from the body.
                var userName = http.User.FindFirstValue(ClaimTypes.Name);
                if (string.IsNullOrEmpty(userName))
                    return Results.Unauthorized();
                return await HandleAsync(request, service, userName, http.RequestAborted);
            })
            .Produces<CreateSubscriptionResponse>(StatusCodes.Status201Created)
            .WithTags("SubscriptionEndpoints");
    }

    public Task<IResult> HandleAsync(CreateSubscriptionRequest request, ISubscriptionService service) =>
        HandleAsync(request, service, string.Empty, CancellationToken.None);

    public async Task<IResult> HandleAsync(CreateSubscriptionRequest request, ISubscriptionService service,
        string userName, CancellationToken ct)
    {
        var response = new CreateSubscriptionResponse(request.CorrelationId());
        var subscription = await service.SubscribeAsync(userName, request.PlanHandle, ct);
        response.Subscription = SubscriptionDto.From(subscription);
        return Results.Created("api/my-subscriptions", response);
    }
}
