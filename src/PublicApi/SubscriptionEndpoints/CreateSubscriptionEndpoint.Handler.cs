using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Maxio;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Subscribes the authenticated user to a Maxio subscription plan
/// </summary>
public class CreateSubscriptionEndpoint : IEndpoint<IResult, CreateSubscriptionRequest, ISubscriptionBillingService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async (
                CreateSubscriptionRequest request,
                ISubscriptionBillingService service,
                ClaimsPrincipal user,
                CancellationToken cancellationToken) =>
            {
                return await HandleAsync(request, service, user, cancellationToken);
            })
            .Produces<CreateSubscriptionResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public Task<IResult> HandleAsync(
        CreateSubscriptionRequest request,
        ISubscriptionBillingService service)
    {
        return HandleAsync(request, service, new ClaimsPrincipal(), CancellationToken.None);
    }

    public async Task<IResult> HandleAsync(
        CreateSubscriptionRequest request,
        ISubscriptionBillingService service,
        ClaimsPrincipal user,
        CancellationToken cancellationToken)
    {
        var userReference = SubscriptionIdentity.GetUserReference(user);
        if (string.IsNullOrWhiteSpace(userReference))
        {
            return Results.Unauthorized();
        }

        var planHandle = request.ResolvePlanHandle();
        var planId = request.ResolvePlanId();
        if (string.IsNullOrWhiteSpace(planHandle) && !planId.HasValue)
        {
            return Results.BadRequest(new
            {
                error = "A plan handle (planHandle or productHandle) or plan id is required."
            });
        }

        try
        {
            var result = await service.SubscribeAsync(
                userReference,
                SubscriptionIdentity.GetUserEmail(user, userReference),
                planHandle,
                planId,
                cancellationToken);

            var response = new CreateSubscriptionResponse(request.CorrelationId())
            {
                Subscription = result.Subscription,
                Created = result.Created
            };

            if (result.Created)
            {
                return Results.Created($"api/subscriptions/{result.Subscription.Id}", response);
            }

            return Results.Ok(response);
        }
        catch (SubscriptionPlanNotFoundException ex)
        {
            return SubscriptionEndpointResults.NotFound(ex.Message);
        }
        catch (MaxioCatalogNotFoundException ex)
        {
            return SubscriptionEndpointResults.NotFound(ex.Message);
        }
        catch (MaxioApiException ex)
        {
            return SubscriptionEndpointResults.FromMaxioException(ex);
        }
    }
}
