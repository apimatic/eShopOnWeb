using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public sealed class CreateSubscriptionEndpoint : IEndpoint<IResult, CreateSubscriptionRequest, SubscriptionEnrollmentService>
{
    public Task<IResult> HandleAsync(CreateSubscriptionRequest request, SubscriptionEnrollmentService service) =>
        HandleAsync(request, null, service, CancellationToken.None);

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions", async (
                CreateSubscriptionRequest request,
                HttpContext context,
                SubscriptionEnrollmentService service,
                CancellationToken cancellationToken) =>
                await HandleAsync(request, context.User.Identity?.Name, service, cancellationToken))
            .RequireAuthorization()
            .Produces<MySubscriptionDto>(StatusCodes.Status200OK)
            .Produces<MySubscriptionDto>(StatusCodes.Status201Created)
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status401Unauthorized)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict)
            .ProducesProblem(StatusCodes.Status502BadGateway)
            .ProducesProblem(StatusCodes.Status503ServiceUnavailable)
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(
        CreateSubscriptionRequest request,
        string? username,
        SubscriptionEnrollmentService service,
        CancellationToken cancellationToken)
    {
        try
        {
            var result = await service.SubscribeAsync(username, request?.PlanHandle, cancellationToken);
            return result.Created
                ? Results.Created("/api/my-subscriptions", result.Subscription)
                : Results.Ok(result.Subscription);
        }
        catch (SubscriptionFlowException exception)
        {
            return Results.Problem(title: "Subscription request failed", detail: exception.Message, statusCode: exception.StatusCode);
        }
        catch (MaxioApiException exception)
        {
            return SubscriptionEndpointErrors.FromMaxio(exception);
        }
        catch (System.InvalidOperationException)
        {
            return SubscriptionEndpointErrors.BillingUnavailable();
        }
        catch (System.Net.Http.HttpRequestException)
        {
            return SubscriptionEndpointErrors.BillingUnavailable();
        }
        catch (System.Threading.Tasks.TaskCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return SubscriptionEndpointErrors.BillingUnavailable();
        }
        catch (System.Text.Json.JsonException)
        {
            return SubscriptionEndpointErrors.InvalidMaxioResponse();
        }
    }
}
