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

public sealed class MySubscriptionsEndpoint : IEndpoint<IResult, SubscriptionBillingService>
{
    private static readonly System.TimeSpan RequestBudget = System.TimeSpan.FromSeconds(30);
    private readonly IHttpContextAccessor _httpContextAccessor;

    public MySubscriptionsEndpoint(IHttpContextAccessor httpContextAccessor)
    {
        _httpContextAccessor = httpContextAccessor;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet(
                "api/my-subscriptions",
                [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
                async (SubscriptionBillingService billingService) => await HandleAsync(billingService))
            .Produces<MySubscriptionsResponse>()
            .ProducesProblem(StatusCodes.Status502BadGateway)
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(SubscriptionBillingService billingService)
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
            return Results.Ok(await billingService.GetMySubscriptionsAsync(userId, budget.Token, callerToken));
        }
        catch (SubscriptionUserNotFoundException)
        {
            return Results.Unauthorized();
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
