using System.Threading.Tasks;
using AutoMapper;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.MaxioBilling;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionPlanEndpoints;

/// <summary>
/// List Subscription Plans
/// </summary>
public class ListSubscriptionPlansEndpoint : IEndpoint<IResult, ListSubscriptionPlansRequest, ISubscriptionBillingService>
{
    private readonly IMapper _mapper;

    public ListSubscriptionPlansEndpoint(IMapper mapper)
    {
        _mapper = mapper;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscription-plans",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            async (ISubscriptionBillingService subscriptionBillingService) =>
            {
                return await HandleAsync(new ListSubscriptionPlansRequest(), subscriptionBillingService);
            })
            .Produces<ListSubscriptionPlansResponse>()
            .Produces<ErrorResponse>(StatusCodes.Status502BadGateway)
            .WithTags("SubscriptionPlanEndpoints");
    }

    public async Task<IResult> HandleAsync(ListSubscriptionPlansRequest request, ISubscriptionBillingService subscriptionBillingService)
    {
        try
        {
            var response = new ListSubscriptionPlansResponse(request.CorrelationId());

            var plans = await subscriptionBillingService.GetPlansAsync();
            foreach (var plan in plans)
            {
                response.SubscriptionPlans.Add(_mapper.Map<SubscriptionPlanDto>(plan));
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