using System.Security.Claims;
using System.Threading.Tasks;
using AutoMapper;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.MaxioBilling;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Subscribe the authenticated user to a plan
/// </summary>
public class CreateSubscriptionEndpoint : IEndpoint<IResult, CreateSubscriptionRequest, ISubscriptionBillingService>
{
    private readonly IMapper _mapper;

    public CreateSubscriptionEndpoint(IMapper mapper)
    {
        _mapper = mapper;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            async (CreateSubscriptionRequest request, ClaimsPrincipal user, ISubscriptionBillingService subscriptionBillingService) =>
            {
                // The caller's identity comes from the JWT bearer token, never the request body.
                request.UserName = user.GetUserName();
                return await HandleAsync(request, subscriptionBillingService);
            })
            .Produces<CreateSubscriptionResponse>()
            .Produces<ErrorResponse>(StatusCodes.Status400BadRequest)
            .Produces<ErrorResponse>(StatusCodes.Status404NotFound)
            .Produces<ErrorResponse>(StatusCodes.Status422UnprocessableEntity)
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(CreateSubscriptionRequest request, ISubscriptionBillingService subscriptionBillingService)
    {
        if (string.IsNullOrWhiteSpace(request.ProductHandle))
        {
            return Results.BadRequest(new ErrorResponse(new[]
            {
                "The request must include the handle of the plan to subscribe to (see GET /api/subscription-plans)."
            }));
        }

        try
        {
            var result = await subscriptionBillingService.SubscribeAsync(request.UserName!, request.ProductHandle);

            var response = new CreateSubscriptionResponse(request.CorrelationId())
            {
                Subscription = _mapper.Map<SubscriptionDto>(result.Subscription),
                IsNew = result.IsNewSubscription,
                Customer = new CustomerDto
                {
                    Id = result.CustomerId,
                    Reference = result.Subscriber.Reference,
                    Email = result.Subscriber.Email
                }
            };

            return Results.Ok(response);
        }
        catch (MaxioConfigurationException ex)
        {
            return MaxioBillingErrorResults.FromConfiguration(ex);
        }
        catch (MaxioBillingException ex)
        {
            return MaxioBillingErrorResults.FromBilling(ex);
        }
    }
}