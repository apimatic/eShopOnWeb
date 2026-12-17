using System;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class CreateSubscriptionEndpoint : IEndpoint<IResult, CreateSubscriptionRequest, ISubscriptionService>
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
            (CreateSubscriptionRequest request, ISubscriptionService subscriptionService) =>
            {
                return await HandleAsync(request, subscriptionService);
            })
            .Produces<CreateSubscriptionResponse>(StatusCodes.Status201Created)
            .Produces<CreateSubscriptionResponse>(StatusCodes.Status200OK)
            .Produces<ApiError>(StatusCodes.Status400BadRequest)
            .Produces<ApiError>(StatusCodes.Status404NotFound)
            .Produces<ApiError>(StatusCodes.Status422UnprocessableEntity)
            .Produces<ApiError>(StatusCodes.Status502BadGateway)
            .Produces<ApiError>(StatusCodes.Status503ServiceUnavailable)
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(CreateSubscriptionRequest request, ISubscriptionService subscriptionService)
    {
        var userName = SubscriptionEndpointHelpers.GetUserName(_httpContextAccessor.HttpContext);
        if (userName is null)
        {
            return SubscriptionEndpointHelpers.Unauthorized("The authenticated user identity was not found in the token.");
        }

        if (request is null)
        {
            return SubscriptionEndpointHelpers.ValidationError("A request body is required.");
        }

        var planHandle = request.ResolvePlanHandle();
        if (planHandle is null)
        {
            return SubscriptionEndpointHelpers.ValidationError("A plan handle is required. Provide 'planHandle' in the request body.");
        }

        var cancellationToken = SubscriptionEndpointHelpers.GetCancellationToken(_httpContextAccessor);

        try
        {
            var result = await subscriptionService.SubscribeAsync(userName, planHandle, cancellationToken);
            var response = new CreateSubscriptionResponse
            {
                Subscription = SubscriptionDto.FromDomain(result.Subscription),
                Created = result.Created
            };

            if (result.Created)
            {
                return Results.Created("api/my-subscriptions", response);
            }

            return Results.Ok(response);
        }
        catch (SubscriptionPlanNotFoundException ex)
        {
            return SubscriptionEndpointHelpers.PlanNotFound(ex);
        }
        catch (MaxioConfigurationException ex)
        {
            return SubscriptionEndpointHelpers.ConfigurationError(ex);
        }
        catch (MaxioApiException ex)
        {
            return SubscriptionEndpointHelpers.MaxioError(ex);
        }
    }
}
