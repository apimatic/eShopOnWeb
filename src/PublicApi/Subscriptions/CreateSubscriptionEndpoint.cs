using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public sealed class CreateSubscriptionEndpoint : IEndpoint<IResult, SubscribeRequest, IMaxioSubscriptionService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            async (SubscribeRequest request,
                IMaxioSubscriptionService service, CancellationToken cancellationToken) =>
            {
                return await HandleAsync(request, service, cancellationToken);
            })
            .Produces<MySubscriptionResponse>(StatusCodes.Status201Created)
            .Produces<MySubscriptionResponse>(StatusCodes.Status200OK)
            .ProducesProblem(StatusCodes.Status502BadGateway)
            .WithTags("Subscriptions");
    }

    public Task<IResult> HandleAsync(SubscribeRequest request, IMaxioSubscriptionService service) =>
        HandleAsync(request, service, CancellationToken.None);

    private static async Task<IResult> HandleAsync(
        SubscribeRequest request,
        IMaxioSubscriptionService service,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(request.PlanHandle))
        {
            return Results.BadRequest(new { error = "PlanHandle is required." });
        }

        try
        {
            var result = await service.SubscribeAsync(request.PlanHandle, cancellationToken);
            if (!result.Created)
            {
                return Results.Ok(result.Subscription);
            }

            return Results.Created("/api/my-subscriptions", result.Subscription);
        }
        catch (SubscriptionPlanNotFoundException)
        {
            return Results.NotFound(new { error = "The requested subscription plan was not found." });
        }
        catch (SubscriptionRequiresPaymentMethodException)
        {
            return Results.Conflict(new { error = "This plan requires a payment method before enrollment." });
        }
        catch (SubscriptionIdentityException)
        {
            return Results.Unauthorized();
        }
        catch (MaxioBillingException)
        {
            return Results.Problem(
                statusCode: StatusCodes.Status502BadGateway,
                title: "Subscription billing is unavailable.");
        }
    }
}
