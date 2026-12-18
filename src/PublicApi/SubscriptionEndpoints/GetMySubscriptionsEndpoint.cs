using System.Collections.Generic;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Maxio;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// List the logged-in shopper's Maxio subscriptions
/// </summary>
public class GetMySubscriptionsEndpoint : IEndpoint<IResult, IMaxioBillingService, HttpContext>
{
    private readonly IAppLogger<GetMySubscriptionsEndpoint> _logger;

    public GetMySubscriptionsEndpoint(IAppLogger<GetMySubscriptionsEndpoint> logger)
    {
        _logger = logger;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-subscriptions",
            async (IMaxioBillingService billingService, HttpContext httpContext) =>
            {
                return await HandleAsync(billingService, httpContext);
            })
            .RequireAuthorization(new AuthorizeAttribute { AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme })
            .Produces<GetMySubscriptionsResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(IMaxioBillingService billingService, HttpContext httpContext)
    {
        var customer = SubscriptionIdentity.FromPrincipal(httpContext.User);
        if (customer is null)
        {
            return Results.Unauthorized();
        }

        try
        {
            var result = await billingService.GetSubscriptionsAsync(customer.Reference, httpContext.RequestAborted);
            var response = new GetMySubscriptionsResponse
            {
                CustomerId = result.CustomerId,
                CustomerReference = result.CustomerReference
            };

            foreach (var subscription in result.Subscriptions)
            {
                response.Subscriptions.Add(SubscriptionDto.FromModel(subscription));
            }

            return Results.Ok(response);
        }
        catch (MaxioApiException ex)
        {
            _logger.LogWarning("Failed to load Maxio subscriptions for {CustomerReference}: {Message}", customer.Reference, ex.Message);
            return SubscriptionEndpointResults.FromMaxioException(ex);
        }
        catch (System.InvalidOperationException ex)
        {
            _logger.LogWarning("Maxio billing configuration is incomplete: {Message}", ex.Message);
            return SubscriptionEndpointResults.FromConfigurationError(ex);
        }
    }
}

public class GetMySubscriptionsResponse : BaseResponse
{
    public long? CustomerId { get; set; }
    public string CustomerReference { get; set; } = string.Empty;
    public List<SubscriptionDto> Subscriptions { get; set; } = new();
}
