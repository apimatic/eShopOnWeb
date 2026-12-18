using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Billing;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class MySubscriptionsEndpoint : IEndpoint<IResult, IMaxioBillingService>
{
    private readonly IHttpContextAccessor _httpContextAccessor;
    private readonly ILogger<MySubscriptionsEndpoint> _logger;

    public MySubscriptionsEndpoint(
        IHttpContextAccessor httpContextAccessor,
        ILogger<MySubscriptionsEndpoint> logger)
    {
        _httpContextAccessor = httpContextAccessor;
        _logger = logger;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapGet("api/my-subscriptions",
            async (IMaxioBillingService billingService, HttpContext httpContext, CancellationToken cancellationToken) =>
            {
                return await HandleAsync(billingService, httpContext, cancellationToken);
            })
            .RequireAuthorization(new AuthorizeAttribute { AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme })
            .Produces<ListMySubscriptionsResponse>()
            .WithTags("SubscriptionEndpoints");
    }

    public Task<IResult> HandleAsync(IMaxioBillingService request)
    {
        var httpContext = _httpContextAccessor.HttpContext;
        var cancellationToken = httpContext?.RequestAborted ?? CancellationToken.None;
        return HandleAsync(request, httpContext, cancellationToken);
    }

    private async Task<IResult> HandleAsync(
        IMaxioBillingService billingService,
        HttpContext? httpContext,
        CancellationToken cancellationToken)
    {
        try
        {
            if (httpContext == null)
            {
                return Results.Unauthorized();
            }

            var userManager = httpContext.RequestServices.GetRequiredService<UserManager<ApplicationUser>>();
            var shopper = await SubscriptionEndpointHelper.ResolveShopperAsync(httpContext.User, userManager);
            if (shopper == null)
            {
                return Results.Unauthorized();
            }

            var subscriptions = await billingService.GetSubscriptionsAsync(shopper.CustomerReference, cancellationToken);
            var response = new ListMySubscriptionsResponse
            {
                Subscriptions = subscriptions.Select(SubscriptionDtoMapper.Map).ToList()
            };
            return Results.Ok(response);
        }
        catch (Exception exception) when (exception is BillingValidationException or BillingConfigurationException or MaxioApiException)
        {
            return SubscriptionEndpointHelper.MapException(exception, _logger);
        }
    }
}
