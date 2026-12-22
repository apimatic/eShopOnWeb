using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.Infrastructure.Maxio;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Subscribes the authenticated user to a plan (hero flow: Subscribe).
/// </summary>
/// <remarks>
/// Idempotent: a Maxio customer is ensured for the caller (keyed by the eShopOnWeb user id stored as
/// the Maxio customer reference) and, when the user already holds a non-ended subscription to the
/// requested plan, that subscription is returned instead of creating a second one. A repeated request
/// therefore never produces duplicate customers or subscriptions.
/// </remarks>
public class SubscriptionCreateEndpoint : IEndpoint<IResult, CreateSubscriptionRequest, ISubscriptionBillingService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            async (
                HttpContext httpContext,
                CreateSubscriptionRequest request,
                ISubscriptionBillingService billingService,
                UserManager<ApplicationUser> userManager) =>
            {
                var (userId, userName, error) = await SubscriptionEndpointHelpers.ResolveUserAsync(httpContext, userManager);
                if (error is not null)
                {
                    return error;
                }

                // The identity is taken from the validated JWT, never from the request body.
                request.UserId = userId!;
                request.UserName = userName!;

                return await HandleAsync(request, billingService);
            })
            .RequireAuthorization(JwtBearerDefaults.AuthenticationScheme)
            .Produces<CreateSubscriptionResponse>(StatusCodes.Status200OK)
            .Produces<CreateSubscriptionResponse>(StatusCodes.Status201Created)
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(CreateSubscriptionRequest request, ISubscriptionBillingService billingService)
    {
        var response = new CreateSubscriptionResponse(request.CorrelationId());

        if (string.IsNullOrWhiteSpace(request.ProductHandle) && request.ProductId is null)
        {
            return SubscriptionEndpointHelpers.Problem(
                "Provide 'productHandle' or 'productId' to identify the plan to subscribe to.",
                StatusCodes.Status400BadRequest, "Bad request", request.CorrelationId());
        }

        try
        {
            var enrollment = await billingService.SubscribeAsync(
                request.UserId!, request.UserName!, request.ProductHandle, request.ProductId);

            response.Subscription = SubscriptionDto.FromSubscription(enrollment.Subscription);
            response.Created = enrollment.Created;

            return enrollment.Created
                ? Results.Json(response, statusCode: StatusCodes.Status201Created)
                : Results.Ok(response);
        }
        catch (MaxioApiException ex)
        {
            return SubscriptionEndpointHelpers.ToProblem(ex, request.CorrelationId());
        }
    }
}