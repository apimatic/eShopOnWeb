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

public sealed class CreateSubscriptionEndpoint : IEndpoint<IResult, SubscribeToPlanRequest, SubscriptionBillingService>
{
    private static readonly TimeSpan RequestBudget = TimeSpan.FromSeconds(30);
    private readonly IHttpContextAccessor _httpContextAccessor;

    public CreateSubscriptionEndpoint(IHttpContextAccessor httpContextAccessor)
    {
        _httpContextAccessor = httpContextAccessor;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost(
                "api/subscriptions",
                [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
                async (SubscribeToPlanRequest request, SubscriptionBillingService billingService) =>
                    await HandleAsync(request, billingService))
            .Produces<SubscriptionSummaryResponse>()
            .Produces(StatusCodes.Status202Accepted)
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status502BadGateway)
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(SubscribeToPlanRequest request, SubscriptionBillingService billingService)
    {
        var context = _httpContextAccessor.HttpContext;
        var userId = context?.User.FindFirstValue(ClaimTypes.NameIdentifier);
        if (string.IsNullOrWhiteSpace(userId))
        {
            return Results.Unauthorized();
        }

        var callerToken = context?.RequestAborted ?? CancellationToken.None;
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(callerToken);
        budget.CancelAfter(RequestBudget);

        try
        {
            var result = await billingService.SubscribeAsync(userId, request.ProductHandle, budget.Token, callerToken);
            return result.Status == "pending_confirmation"
                ? Results.Accepted("/api/my-subscriptions", result)
                : Results.Ok(result);
        }
        catch (SubscriptionPlanNotFoundException)
        {
            return Results.Problem(statusCode: StatusCodes.Status404NotFound, title: "The requested subscription plan is not available.");
        }
        catch (SubscriptionUserNotFoundException)
        {
            return Results.Unauthorized();
        }
        catch (CustomerEmailRequiredException)
        {
            return Results.Problem(statusCode: StatusCodes.Status400BadRequest, title: "An email address is required before subscribing.");
        }
        catch (MaxioBillingFailureException exception)
        {
            return SubscriptionEndpointErrors.FromMaxioFailure(exception);
        }
        catch (OperationCanceledException) when (!callerToken.IsCancellationRequested)
        {
            return SubscriptionEndpointErrors.DeadlineExceeded();
        }
    }
}
