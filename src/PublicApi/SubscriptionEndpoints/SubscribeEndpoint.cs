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

public sealed class SubscribeEndpoint : IEndpoint<IResult, SubscribeRequest, SubscriptionBillingService>
{
    private readonly IHttpContextAccessor _httpContextAccessor;

    public SubscribeEndpoint(IHttpContextAccessor httpContextAccessor)
    {
        _httpContextAccessor = httpContextAccessor;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (HttpContext context,
                SubscribeRequest request,
                SubscriptionBillingService billingService,
                CancellationToken cancellationToken) =>
            {
                return await ExecuteAsync(context, request, billingService, cancellationToken);
            })
            .Produces<SubscribeResponse>()
            .Produces<SubscribeResponse>(202)
            .ProducesProblem(400)
            .ProducesProblem(409)
            .ProducesProblem(422)
            .ProducesProblem(502)
            .ProducesProblem(504)
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(SubscribeRequest request, SubscriptionBillingService billingService)
    {
        var context = _httpContextAccessor.HttpContext;
        if (context is null)
        {
            return Results.Unauthorized();
        }

        return await ExecuteAsync(context, request, billingService, context.RequestAborted);
    }

    private static async Task<IResult> ExecuteAsync(
        HttpContext context,
        SubscribeRequest request,
        SubscriptionBillingService billingService,
        CancellationToken cancellationToken)
    {
        var userId = context.User.FindFirstValue(ClaimTypes.NameIdentifier);
        if (string.IsNullOrWhiteSpace(userId))
        {
            return Results.Unauthorized();
        }

        using var deadline = CreateDeadline(cancellationToken);
        try
        {
            var result = await billingService.SubscribeAsync(userId, request.ProductHandle, deadline.Token);
            return result.IsPending
                ? Results.Accepted("/api/my-subscriptions", result)
                : Results.Ok(result);
        }
        catch (SubscriptionBillingException exception)
        {
            return Results.Problem(exception.Message, statusCode: exception.StatusCode);
        }
        catch (OperationCanceledException) when (!context.RequestAborted.IsCancellationRequested)
        {
            return Results.Problem("The billing request is still being reconciled.", statusCode: 504);
        }
    }

    private static CancellationTokenSource CreateDeadline(CancellationToken requestToken)
    {
        var deadline = CancellationTokenSource.CreateLinkedTokenSource(requestToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(20));
        return deadline;
    }
}
