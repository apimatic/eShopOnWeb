using System;
using System.Collections.Generic;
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
    private readonly IHttpContextAccessor _httpContextAccessor;

    public MySubscriptionsEndpoint(IHttpContextAccessor httpContextAccessor)
    {
        _httpContextAccessor = httpContextAccessor;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (HttpContext context,
                SubscriptionBillingService billingService,
                CancellationToken cancellationToken) =>
            {
                var userId = context.User.FindFirstValue(ClaimTypes.NameIdentifier);
                if (string.IsNullOrWhiteSpace(userId))
                {
                    return Results.Unauthorized();
                }

                using var deadline = CreateDeadline(cancellationToken);
                try
                {
                    IReadOnlyList<SubscriptionSummaryDto> subscriptions =
                        await billingService.GetMySubscriptionsAsync(userId, deadline.Token);
                    return Results.Ok(subscriptions);
                }
                catch (SubscriptionBillingException exception)
                {
                    return Results.Problem(exception.Message, statusCode: exception.StatusCode);
                }
                catch (OperationCanceledException) when (!context.RequestAborted.IsCancellationRequested)
                {
                    return Results.Problem("The billing provider did not respond in time.", statusCode: 504);
                }
            })
            .Produces<IReadOnlyList<SubscriptionSummaryDto>>()
            .ProducesProblem(502)
            .ProducesProblem(504)
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(SubscriptionBillingService billingService)
    {
        var context = _httpContextAccessor.HttpContext;
        if (context is null)
        {
            return Results.Unauthorized();
        }

        var userId = context.User.FindFirstValue(ClaimTypes.NameIdentifier);
        if (string.IsNullOrWhiteSpace(userId))
        {
            return Results.Unauthorized();
        }

        using var deadline = CreateDeadline(context.RequestAborted);
        try
        {
            IReadOnlyList<SubscriptionSummaryDto> subscriptions =
                await billingService.GetMySubscriptionsAsync(userId, deadline.Token);
            return Results.Ok(subscriptions);
        }
        catch (SubscriptionBillingException exception)
        {
            return Results.Problem(exception.Message, statusCode: exception.StatusCode);
        }
        catch (OperationCanceledException) when (!context.RequestAborted.IsCancellationRequested)
        {
            return Results.Problem("The billing provider did not respond in time.", statusCode: 504);
        }
    }

    private static CancellationTokenSource CreateDeadline(CancellationToken requestToken)
    {
        var deadline = CancellationTokenSource.CreateLinkedTokenSource(requestToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(20));
        return deadline;
    }
}
