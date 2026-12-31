using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling.Core.Exceptions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public sealed class CreateSubscriptionEndpoint : IEndpoint<IResult, SubscribeRequest, MaxioSubscriptionBillingService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async (
                SubscribeRequest request,
                MaxioSubscriptionBillingService service,
                HttpContext context) =>
            {
                return await HandleAsync(request, service, context.User, context.RequestAborted);
            })
            .RequireAuthorization()
            .Produces<SubscriptionEnrollmentOutcome>(StatusCodes.Status200OK)
            .Produces<SubscriptionEnrollmentOutcome>(StatusCodes.Status201Created)
            .Produces<SubscriptionEnrollmentOutcome>(StatusCodes.Status202Accepted)
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status422UnprocessableEntity)
            .ProducesProblem(StatusCodes.Status502BadGateway)
            .WithTags("SubscriptionEndpoints");
    }

    public Task<IResult> HandleAsync(SubscribeRequest request, MaxioSubscriptionBillingService service) =>
        HandleAsync(request, service, new ClaimsPrincipal(), CancellationToken.None);

    private static async Task<IResult> HandleAsync(
        SubscribeRequest request,
        MaxioSubscriptionBillingService service,
        ClaimsPrincipal user,
        CancellationToken cancellationToken)
    {
        var userId = user.FindFirstValue(ClaimTypes.NameIdentifier);
        if (string.IsNullOrWhiteSpace(userId))
        {
            return Results.Unauthorized();
        }

        if (string.IsNullOrWhiteSpace(request.PlanHandle))
        {
            return Results.BadRequest(new { error = "A plan handle is required." });
        }

        try
        {
            var result = await service.SubscribeAsync(userId, request.PlanHandle, cancellationToken);
            return result.Status switch
            {
                "created" => Results.Created("/api/my-subscriptions", result),
                "pending" => Results.Accepted("/api/my-subscriptions", result),
                _ => Results.Ok(result)
            };
        }
        catch (SubscriptionIdentityException)
        {
            return Results.Unauthorized();
        }
        catch (SubscriptionBillingRequestException exception)
        {
            return Results.BadRequest(new { error = exception.Message });
        }
        catch (SubscriptionPlanNotFoundException)
        {
            return Results.BadRequest(new { error = "The requested plan is not currently offered." });
        }
        catch (SubscriptionBillingRejectedException exception)
        {
            return Results.Problem(
                title: "The subscription could not be created.",
                detail: exception.Message,
                statusCode: StatusCodes.Status422UnprocessableEntity);
        }
        catch (SubscriptionBillingUnavailableException exception)
        {
            return Results.Problem(
                title: "Subscription billing is temporarily unavailable.",
                detail: exception.Message,
                statusCode: StatusCodes.Status502BadGateway);
        }
        catch (SdkException)
        {
            return Results.Problem(
                title: "Subscription billing is temporarily unavailable.",
                statusCode: StatusCodes.Status502BadGateway);
        }
    }
}
