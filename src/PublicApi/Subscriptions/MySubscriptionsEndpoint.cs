using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public sealed class MySubscriptionsEndpoint : IEndpoint<IResult, MySubscriptionsRequest, SubscriptionEnrollmentService>
{
    public Task<IResult> HandleAsync(MySubscriptionsRequest request, SubscriptionEnrollmentService service) =>
        HandleAsync(null, service, CancellationToken.None);

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-subscriptions", async (
                HttpContext context,
                SubscriptionEnrollmentService service,
                CancellationToken cancellationToken) =>
                await HandleAsync(context.User.Identity?.Name, service, cancellationToken))
            .RequireAuthorization()
            .Produces<MySubscriptionDto[]>()
            .ProducesProblem(StatusCodes.Status401Unauthorized)
            .ProducesProblem(StatusCodes.Status502BadGateway)
            .ProducesProblem(StatusCodes.Status503ServiceUnavailable)
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(
        string? username,
        SubscriptionEnrollmentService service,
        CancellationToken cancellationToken)
    {
        try
        {
            var subscriptions = await service.GetMySubscriptionsAsync(username, cancellationToken);
            return Results.Ok(subscriptions);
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
