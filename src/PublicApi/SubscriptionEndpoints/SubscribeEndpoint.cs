using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>Enrolls the authenticated eShopOnWeb account in a Maxio plan.</summary>
public sealed class SubscribeEndpoint : IEndpoint<IResult, SubscribeRequest>
{
    private readonly ISubscriptionBillingService _billingService;
    private readonly IHttpContextAccessor _httpContextAccessor;

    public SubscribeEndpoint(ISubscriptionBillingService billingService, IHttpContextAccessor httpContextAccessor)
    {
        _billingService = billingService;
        _httpContextAccessor = httpContextAccessor;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions", async (SubscribeRequest request, ClaimsPrincipal principal, CancellationToken cancellationToken) =>
                await HandleAsync(request, principal, cancellationToken))
            .RequireAuthorization()
            .Produces<MySubscriptionDto>(StatusCodes.Status201Created)
            .Produces<MySubscriptionDto>(StatusCodes.Status200OK)
            .Produces(StatusCodes.Status400BadRequest)
            .Produces(StatusCodes.Status404NotFound)
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(SubscribeRequest request, ClaimsPrincipal principal, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(request.ProductHandle))
        {
            return Results.BadRequest(new { error = "productHandle is required." });
        }

        var userId = principal.FindFirstValue(ClaimTypes.NameIdentifier);
        if (string.IsNullOrWhiteSpace(userId))
        {
            return Results.Unauthorized();
        }

        try
        {
            var result = await _billingService.SubscribeAsync(userId, request.ProductHandle, cancellationToken);
            return result.Created
                ? Results.Created("/api/my-subscriptions", result.Subscription)
                : Results.Ok(result.Subscription);
        }
        catch (SubscriptionNotFoundException exception)
        {
            return Results.NotFound(new { error = exception.Message });
        }
        catch (SubscriptionInProgressException exception)
        {
            return Results.Conflict(new { error = exception.Message });
        }
        catch (SubscriptionAccountNotFoundException)
        {
            return Results.Unauthorized();
        }
    }

    public Task<IResult> HandleAsync(SubscribeRequest request) => HandleAsync(
        request,
        _httpContextAccessor.HttpContext?.User ?? new ClaimsPrincipal(),
        _httpContextAccessor.HttpContext?.RequestAborted ?? CancellationToken.None);
}
