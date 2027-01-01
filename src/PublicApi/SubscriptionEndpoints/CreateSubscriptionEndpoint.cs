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

public sealed class CreateSubscriptionEndpoint : IEndpoint<IResult, EnrollSubscriptionRequest, Maxio.MaxioSubscriptionService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
                [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
                async (Maxio.MaxioSubscriptionRequest request,
                    ClaimsPrincipal principal,
                    Maxio.MaxioSubscriptionService subscriptions,
                    CancellationToken cancellationToken) =>
                {
                    var userId = principal.FindFirstValue(ClaimTypes.NameIdentifier);
                    if (string.IsNullOrWhiteSpace(userId))
                    {
                        return Results.Unauthorized();
                    }

                    if (string.IsNullOrWhiteSpace(request.PlanHandle))
                    {
                        return Results.BadRequest(new { error = "planHandle is required." });
                    }

                    return await HandleAsync(new EnrollSubscriptionRequest(userId, request.PlanHandle, cancellationToken), subscriptions);
                })
            .Produces<Maxio.MySubscriptionDto>(StatusCodes.Status200OK)
            .Produces(StatusCodes.Status400BadRequest)
            .Produces(StatusCodes.Status401Unauthorized)
            .Produces(StatusCodes.Status404NotFound)
            .Produces(StatusCodes.Status409Conflict)
            .Produces(StatusCodes.Status422UnprocessableEntity)
            .Produces(StatusCodes.Status502BadGateway)
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(
        EnrollSubscriptionRequest request,
        Maxio.MaxioSubscriptionService subscriptions)
    {
        try
        {
            var subscription = await subscriptions.SubscribeAsync(request.UserId, request.PlanHandle, request.CancellationToken);
            return Results.Ok(subscription);
        }
        catch (Maxio.SubscriptionPlanNotFoundException)
        {
            return Results.NotFound(new { error = "The requested subscription plan is not available." });
        }
        catch (Maxio.SubscriptionPaymentMethodRequiredException)
        {
            return Results.UnprocessableEntity(new { error = "This plan requires a payment method." });
        }
        catch (Maxio.SubscriptionEnrollmentConflictException)
        {
            return Results.Conflict(new { error = "The subscription request is still being reconciled. Retry shortly." });
        }
        catch (Maxio.MaxioBillingException)
        {
            return Results.Problem("The billing service could not complete the subscription request.", statusCode: StatusCodes.Status502BadGateway);
        }
    }
}

public sealed record EnrollSubscriptionRequest(string UserId, string PlanHandle, CancellationToken CancellationToken);
