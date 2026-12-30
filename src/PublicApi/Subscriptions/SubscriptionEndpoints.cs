using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Subscriptions;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public sealed class SubscriptionPlanListEndpoint : IEndpoint<IResult, MaxioBillingService>
{
    private readonly IHttpContextAccessor _httpContextAccessor;

    public SubscriptionPlanListEndpoint(IHttpContextAccessor httpContextAccessor)
    {
        _httpContextAccessor = httpContextAccessor;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscription-plans", (MaxioBillingService service) => HandleAsync(service))
            .RequireAuthorization(new AuthorizeAttribute { AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme })
            .Produces<SubscriptionPlanListResponse>(StatusCodes.Status200OK)
            .Produces<SubscriptionApiError>(StatusCodes.Status502BadGateway)
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(MaxioBillingService service)
    {
        var context = _httpContextAccessor.HttpContext;
        if (context is null)
        {
            return Results.Problem("The request context is unavailable.", statusCode: StatusCodes.Status500InternalServerError);
        }

        try
        {
            return Results.Ok(await service.GetPlansAsync(context.TraceIdentifier, context.RequestAborted));
        }
        catch (SubscriptionBillingException exception)
        {
            return Results.Json(
                new SubscriptionApiError(exception.Code, exception.Message, context.TraceIdentifier),
                statusCode: exception.StatusCode);
        }
    }
}

public sealed class SubscribeEndpoint : IEndpoint<IResult, SubscribeRequest, MaxioBillingService>
{
    private readonly IHttpContextAccessor _httpContextAccessor;

    public SubscribeEndpoint(IHttpContextAccessor httpContextAccessor)
    {
        _httpContextAccessor = httpContextAccessor;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions", (SubscribeRequest request, MaxioBillingService service) => HandleAsync(request, service))
            .RequireAuthorization(new AuthorizeAttribute { AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme })
            .Produces<SubscriptionDto>(StatusCodes.Status200OK)
            .Produces<SubscriptionDto>(StatusCodes.Status202Accepted)
            .Produces<SubscriptionApiError>(StatusCodes.Status400BadRequest)
            .Produces<SubscriptionApiError>(StatusCodes.Status502BadGateway)
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(SubscribeRequest request, MaxioBillingService service)
    {
        var context = _httpContextAccessor.HttpContext;
        if (context is null)
        {
            return Results.Problem("The request context is unavailable.", statusCode: StatusCodes.Status500InternalServerError);
        }

        try
        {
            var result = await service.SubscribeAsync(context.User, request, context.TraceIdentifier, context.RequestAborted);
            return result.IsPending ? Results.Accepted(value: result) : Results.Ok(result);
        }
        catch (SubscriptionBillingException exception)
        {
            return Results.Json(
                new SubscriptionApiError(exception.Code, exception.Message, context.TraceIdentifier),
                statusCode: exception.StatusCode);
        }
    }
}

public sealed class MySubscriptionsEndpoint : IEndpoint<IResult, MaxioBillingService>
{
    private readonly IHttpContextAccessor _httpContextAccessor;

    public MySubscriptionsEndpoint(IHttpContextAccessor httpContextAccessor)
    {
        _httpContextAccessor = httpContextAccessor;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-subscriptions", (MaxioBillingService service) => HandleAsync(service))
            .RequireAuthorization(new AuthorizeAttribute { AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme })
            .Produces<MySubscriptionsResponse>(StatusCodes.Status200OK)
            .Produces<SubscriptionApiError>(StatusCodes.Status502BadGateway)
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(MaxioBillingService service)
    {
        var context = _httpContextAccessor.HttpContext;
        if (context is null)
        {
            return Results.Problem("The request context is unavailable.", statusCode: StatusCodes.Status500InternalServerError);
        }

        try
        {
            return Results.Ok(await service.GetMySubscriptionsAsync(context.User, context.TraceIdentifier, context.RequestAborted));
        }
        catch (SubscriptionBillingException exception)
        {
            return Results.Json(
                new SubscriptionApiError(exception.Code, exception.Message, context.TraceIdentifier),
                statusCode: exception.StatusCode);
        }
    }
}
