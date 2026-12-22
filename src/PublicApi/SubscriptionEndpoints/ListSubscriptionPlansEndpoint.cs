using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Lists the subscription plans and add-on components available in the configured Maxio
/// product family (Maxio is the billing system of record; the list is resolved fresh on
/// every call).
/// </summary>
public class ListSubscriptionPlansEndpoint : IEndpoint<IResult, ListSubscriptionPlansRequest, IMaxioSubscriptionService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/subscription-plans",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
            async (IMaxioSubscriptionService subscriptionService) =>
            {
                // GET endpoints cannot infer a body parameter; the request carries no input.
                return await HandleAsync(new ListSubscriptionPlansRequest(), subscriptionService);
            })
            .Produces<ListSubscriptionPlansResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(ListSubscriptionPlansRequest request, IMaxioSubscriptionService subscriptionService)
    {
        var response = new ListSubscriptionPlansResponse(request.CorrelationId());

        try
        {
            var plans = await subscriptionService.GetPlansAsync();

            response.ProductFamilyHandle = plans.ProductFamilyHandle;
            response.ProductFamilyName = plans.ProductFamilyName;
            foreach (var plan in plans.Plans)
            {
                response.Plans.Add(new SubscriptionPlanDto
                {
                    Handle = plan.Handle,
                    Name = plan.Name,
                    PriceInCents = plan.PriceInCents,
                    Interval = plan.Interval,
                    IntervalUnit = plan.IntervalUnit,
                    RequireCreditCard = plan.RequireCreditCard,
                    Taxable = plan.Taxable,
                });
            }

            foreach (var component in plans.Components)
            {
                response.Components.Add(new SubscriptionComponentDto
                {
                    Handle = component.Handle,
                    Name = component.Name,
                    Kind = component.Kind,
                    PricePerUnitInCents = component.PricePerUnitInCents,
                    UnitName = component.UnitName,
                });
            }
        }
        catch (MaxioBillingException ex)
        {
            return MaxioErrorResults.From(ex);
        }

        return Results.Ok(response);
    }
}