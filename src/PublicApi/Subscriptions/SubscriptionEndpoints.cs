using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public sealed class SubscriptionPlansEndpoint : IEndpoint<IResult, SubscriptionPlansRequest, ISubscriptionBillingService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscription-plans", async (ISubscriptionBillingService service, CancellationToken cancellationToken) =>
            await HandleAsync(new SubscriptionPlansRequest(), service, cancellationToken))
            .RequireAuthorization(new AuthorizeAttribute { AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme })
            .Produces<SubscriptionPlansResponse>()
            .Produces(StatusCodes.Status401Unauthorized)
            .ProducesProblem(StatusCodes.Status502BadGateway)
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(SubscriptionPlansRequest request, ISubscriptionBillingService service)
    {
        return await HandleAsync(request, service, CancellationToken.None);
    }

    private static async Task<IResult> HandleAsync(
        SubscriptionPlansRequest request,
        ISubscriptionBillingService service,
        CancellationToken cancellationToken)
    {
        try
        {
            var response = new SubscriptionPlansResponse(request.CorrelationId());
            response.Plans.AddRange(await service.GetPlansAsync(cancellationToken));
            return Results.Ok(response);
        }
        catch (MaxioApiException)
        {
            return Results.Problem("Maxio Advanced Billing is temporarily unavailable.", statusCode: StatusCodes.Status502BadGateway);
        }
        catch (SubscriptionBillingException exception)
        {
            return Results.Problem(exception.Message, statusCode: exception.StatusCode);
        }
    }
}

public sealed class SubscribeToPlanEndpoint : IEndpoint<IResult, SubscribeToPlanRequest, ISubscriptionBillingService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions", async (
            SubscribeToPlanRequest request,
            HttpContext context,
            ISubscriptionBillingService service,
            CancellationToken cancellationToken) =>
            {
                request.AuthenticatedName = context.User.Identity?.Name;
                return await HandleAsync(request, service, cancellationToken);
            })
            .RequireAuthorization(new AuthorizeAttribute { AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme })
            .Produces<SubscribeToPlanResponse>(StatusCodes.Status201Created)
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict)
            .ProducesProblem(StatusCodes.Status422UnprocessableEntity)
            .ProducesProblem(StatusCodes.Status502BadGateway)
            .ProducesProblem(StatusCodes.Status503ServiceUnavailable)
            .Produces(StatusCodes.Status401Unauthorized)
            .WithTags("SubscriptionEndpoints");
    }

    public Task<IResult> HandleAsync(SubscribeToPlanRequest request, ISubscriptionBillingService service)
    {
        return HandleAsync(request, service, CancellationToken.None);
    }

    private async Task<IResult> HandleAsync(
        SubscribeToPlanRequest request,
        ISubscriptionBillingService service,
        CancellationToken cancellationToken)
    {
        try
        {
            var subscription = await service.SubscribeAsync(request.AuthenticatedName, request.PlanHandle, cancellationToken);
            var response = new SubscribeToPlanResponse(request.CorrelationId())
            {
                Subscription = subscription
            };
            return Results.Created("/api/my-subscriptions", response);
        }
        catch (SubscriptionBillingException exception)
        {
            return Results.Problem(exception.Message, statusCode: exception.StatusCode);
        }
        catch (MaxioApiException)
        {
            return Results.Problem("Maxio Advanced Billing is temporarily unavailable.", statusCode: StatusCodes.Status502BadGateway);
        }
    }
}

public sealed class MySubscriptionsEndpoint : IEndpoint<IResult, MySubscriptionsRequest, ISubscriptionBillingService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-subscriptions", async (HttpContext context, ISubscriptionBillingService service, CancellationToken cancellationToken) =>
            {
                var request = new MySubscriptionsRequest { AuthenticatedName = context.User.Identity?.Name };
                return await HandleAsync(request, service, cancellationToken);
            })
            .RequireAuthorization(new AuthorizeAttribute { AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme })
            .Produces<MySubscriptionsResponse>()
            .Produces(StatusCodes.Status401Unauthorized)
            .ProducesProblem(StatusCodes.Status502BadGateway)
            .WithTags("SubscriptionEndpoints");
    }

    public Task<IResult> HandleAsync(MySubscriptionsRequest request, ISubscriptionBillingService service)
    {
        return HandleAsync(request, service, CancellationToken.None);
    }

    private async Task<IResult> HandleAsync(
        MySubscriptionsRequest request,
        ISubscriptionBillingService service,
        CancellationToken cancellationToken)
    {
        try
        {
            var response = new MySubscriptionsResponse(request.CorrelationId());
            response.Subscriptions.AddRange(await service.GetMySubscriptionsAsync(request.AuthenticatedName, cancellationToken));
            return Results.Ok(response);
        }
        catch (SubscriptionBillingException exception)
        {
            return Results.Problem(exception.Message, statusCode: exception.StatusCode);
        }
        catch (MaxioApiException)
        {
            return Results.Problem("Maxio Advanced Billing is temporarily unavailable.", statusCode: StatusCodes.Status502BadGateway);
        }
    }
}
