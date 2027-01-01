using System.Net.Http;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public static class SubscriptionEndpointMappings
{
    public static void Map(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscription-plans", GetPlansAsync)
            .RequireAuthorization(new AuthorizeAttribute { AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme })
            .Produces<SubscriptionPlanResponse[]>()
            .WithTags("SubscriptionEndpoints");

        app.MapPost("api/subscriptions", CreateSubscriptionAsync)
            .RequireAuthorization(new AuthorizeAttribute { AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme })
            .Produces<SubscribeToPlanResponse>(StatusCodes.Status201Created)
            .Produces<SubscribeToPlanResponse>(StatusCodes.Status200OK)
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status422UnprocessableEntity)
            .ProducesProblem(StatusCodes.Status502BadGateway)
            .ProducesProblem(StatusCodes.Status504GatewayTimeout)
            .WithTags("SubscriptionEndpoints");

        app.MapGet("api/my-subscriptions", GetMySubscriptionsAsync)
            .RequireAuthorization(new AuthorizeAttribute { AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme })
            .Produces<MySubscriptionsResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    private static async Task<IResult> GetPlansAsync(SubscriptionBillingService service)
    {
        try
        {
            return Results.Ok(await service.GetPlansAsync(service.RequestCancellationToken));
        }
        catch (MaxioApiException)
        {
            return Results.Problem("The billing catalog is temporarily unavailable.", statusCode: StatusCodes.Status502BadGateway);
        }
        catch (HttpRequestException)
        {
            return Results.Problem("The billing catalog is temporarily unavailable.", statusCode: StatusCodes.Status502BadGateway);
        }
        catch (JsonException)
        {
            return Results.Problem("The billing catalog returned an invalid response.", statusCode: StatusCodes.Status502BadGateway);
        }
        catch (TaskCanceledException) when (!service.RequestCancellationToken.IsCancellationRequested)
        {
            return Results.Problem("The billing catalog request timed out.", statusCode: StatusCodes.Status504GatewayTimeout);
        }
    }

    private static async Task<IResult> CreateSubscriptionAsync(
        SubscribeToPlanRequest request,
        SubscriptionBillingService service)
    {
        var username = service.GetCurrentUsername();
        if (string.IsNullOrWhiteSpace(username))
        {
            return Results.Unauthorized();
        }

        try
        {
            var result = await service.SubscribeAsync(username, request.PlanHandle?.Trim() ?? string.Empty, service.RequestCancellationToken);
            if (result is null)
            {
                return Results.Unauthorized();
            }

            return result.AlreadySubscribed
                ? Results.Ok(result)
                : Results.Created("/api/my-subscriptions", result);
        }
        catch (SubscriptionPlanNotFoundException)
        {
            return Results.Problem("The requested plan is not available.", statusCode: StatusCodes.Status404NotFound);
        }
        catch (SubscriptionPaymentMethodRequiredException)
        {
            return Results.Problem("This plan requires a payment method, which is not available in this signup flow.", statusCode: StatusCodes.Status422UnprocessableEntity);
        }
        catch (UserEmailRequiredException)
        {
            return Results.Problem("The signed-in account must have an email address before subscribing.", statusCode: StatusCodes.Status422UnprocessableEntity);
        }
        catch (MaxioApiException)
        {
            return Results.Problem("Maxio could not complete the subscription request. Retry shortly or contact support if it persists.", statusCode: StatusCodes.Status502BadGateway);
        }
        catch (HttpRequestException)
        {
            return Results.Problem("Maxio could not be reached. Retry shortly.", statusCode: StatusCodes.Status502BadGateway);
        }
        catch (JsonException)
        {
            return Results.Problem("Maxio returned an invalid subscription response.", statusCode: StatusCodes.Status502BadGateway);
        }
        catch (TaskCanceledException) when (!service.RequestCancellationToken.IsCancellationRequested)
        {
            return Results.Problem("Maxio did not respond before the request timed out.", statusCode: StatusCodes.Status504GatewayTimeout);
        }
    }

    private static async Task<IResult> GetMySubscriptionsAsync(SubscriptionBillingService service)
    {
        var username = service.GetCurrentUsername();
        if (string.IsNullOrWhiteSpace(username))
        {
            return Results.Unauthorized();
        }

        try
        {
            var response = await service.GetMySubscriptionsAsync(username, service.RequestCancellationToken);
            return response is null ? Results.Unauthorized() : Results.Ok(response);
        }
        catch (MaxioApiException)
        {
            return Results.Problem("Subscription details are temporarily unavailable.", statusCode: StatusCodes.Status502BadGateway);
        }
        catch (HttpRequestException)
        {
            return Results.Problem("Subscription details are temporarily unavailable.", statusCode: StatusCodes.Status502BadGateway);
        }
        catch (JsonException)
        {
            return Results.Problem("Maxio returned an invalid subscription response.", statusCode: StatusCodes.Status502BadGateway);
        }
        catch (TaskCanceledException) when (!service.RequestCancellationToken.IsCancellationRequested)
        {
            return Results.Problem("Subscription details could not be loaded before the request timed out.", statusCode: StatusCodes.Status504GatewayTimeout);
        }
    }
}
