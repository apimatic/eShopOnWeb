using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public sealed class SubscriptionPlansEndpoint : IEndpoint<IResult, SubscriptionPlansRequest, SubscriptionEnrollmentService>
{
    public Task<IResult> HandleAsync(SubscriptionPlansRequest request, SubscriptionEnrollmentService service) =>
        HandleAsync(request, service, CancellationToken.None);

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscription-plans", async (SubscriptionEnrollmentService service, CancellationToken cancellationToken) =>
                await HandleAsync(new SubscriptionPlansRequest(), service, cancellationToken))
            .RequireAuthorization()
            .Produces<SubscriptionPlanDto[]>()
            .ProducesProblem(StatusCodes.Status502BadGateway)
            .ProducesProblem(StatusCodes.Status503ServiceUnavailable)
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(
        SubscriptionPlansRequest request,
        SubscriptionEnrollmentService service,
        CancellationToken cancellationToken)
    {
        try
        {
            return Results.Ok(await service.ListPlansAsync(cancellationToken));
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
