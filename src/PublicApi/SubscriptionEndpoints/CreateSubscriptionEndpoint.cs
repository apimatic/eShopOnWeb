using System;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Billing;
using Microsoft.eShopWeb.Infrastructure.Maxio;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Subscribe the authenticated user to a Maxio plan
/// </summary>
public class CreateSubscriptionEndpoint : IEndpoint<IResult, CreateSubscriptionRequest, ISubscriptionBillingService>
{
    private readonly IHttpContextAccessor _httpContextAccessor;

    public CreateSubscriptionEndpoint(IHttpContextAccessor httpContextAccessor)
    {
        _httpContextAccessor = httpContextAccessor;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (CreateSubscriptionRequest request, ISubscriptionBillingService billingService) =>
            {
                return await HandleAsync(request, billingService);
            })
            .Produces<CreateSubscriptionResponse>(StatusCodes.Status201Created)
            .Produces<CreateSubscriptionResponse>(StatusCodes.Status200OK)
            .Produces(StatusCodes.Status400BadRequest)
            .Produces(StatusCodes.Status401Unauthorized)
            .Produces(StatusCodes.Status404NotFound)
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(
        CreateSubscriptionRequest request,
        ISubscriptionBillingService billingService)
    {
        var planHandle = request.ResolvePlanHandle();
        if (string.IsNullOrWhiteSpace(planHandle))
        {
            return Results.BadRequest(new { message = "A planHandle is required." });
        }

        var subscriber = await SubscriptionEndpointMapper.ResolveSubscriberAsync(
            _httpContextAccessor.HttpContext);
        if (subscriber is null)
        {
            return Results.Unauthorized();
        }

        try
        {
            var result = await billingService.SubscribeAsync(subscriber, planHandle);
            var response = new CreateSubscriptionResponse
            {
                Subscription = SubscriptionEndpointMapper.ToDto(result.Subscription),
                Created = result.Created
            };

            return result.Created
                ? Results.Created($"api/subscriptions/{result.Subscription.Id}", response)
                : Results.Ok(response);
        }
        catch (BillingPlanNotFoundException ex)
        {
            return Results.NotFound(new { message = ex.Message });
        }
        catch (ArgumentException ex)
        {
            return Results.BadRequest(new { message = ex.Message });
        }
        catch (BillingConfigurationException ex)
        {
            return Results.Problem(detail: ex.Message, statusCode: StatusCodes.Status500InternalServerError);
        }
        catch (MaxioApiException ex)
        {
            return Results.Problem(
                title: "Maxio billing error",
                detail: ex.Message,
                statusCode: StatusCodes.Status502BadGateway);
        }
    }
}
