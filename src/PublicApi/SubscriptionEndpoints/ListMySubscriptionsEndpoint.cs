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
/// List the authenticated user's subscriptions
/// </summary>
public class ListMySubscriptionsEndpoint : IEndpoint<IResult, ListMySubscriptionsRequest, ISubscriptionBillingService>
{
    private readonly IMapper _mapper;

    public ListMySubscriptionsEndpoint(IMapper mapper)
    {
        _mapper = mapper;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            async (ClaimsPrincipal user, ISubscriptionBillingService subscriptionBillingService) =>
            {
                return await HandleAsync(new ListMySubscriptionsRequest { UserName = user.GetUserName() }, subscriptionBillingService);
            })
            .Produces<ListMySubscriptionsResponse>()
            .Produces<ErrorResponse>(StatusCodes.Status502BadGateway)
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(ListMySubscriptionsRequest request, ISubscriptionBillingService subscriptionBillingService)
    {
        try
        {
            var response = new ListMySubscriptionsResponse(request.CorrelationId());

            var subscriptions = await subscriptionBillingService.GetSubscriptionsAsync(request.UserName!);
            foreach (var subscription in subscriptions)
            {
                response.Subscriptions.Add(_mapper.Map<SubscriptionDto>(subscription));
            }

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