using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.Infrastructure.Maxio;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Subscribe the logged-in shopper to a Maxio subscription plan
/// </summary>
public class CreateSubscriptionEndpoint : IEndpoint<IResult, CreateSubscriptionRequest, IMaxioBillingService, HttpContext>
{
    private readonly IAppLogger<CreateSubscriptionEndpoint> _logger;

    public CreateSubscriptionEndpoint(IAppLogger<CreateSubscriptionEndpoint> logger)
    {
        _logger = logger;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            async (CreateSubscriptionRequest request, IMaxioBillingService billingService, HttpContext httpContext) =>
            {
                return await HandleAsync(request, billingService, httpContext);
            })
            .RequireAuthorization(new AuthorizeAttribute { AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme })
            .Produces<CreateSubscriptionResponse>(StatusCodes.Status201Created)
            .Produces<CreateSubscriptionResponse>(StatusCodes.Status200OK)
            .Produces(StatusCodes.Status400BadRequest)
            .Produces(StatusCodes.Status401Unauthorized)
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(CreateSubscriptionRequest request, IMaxioBillingService billingService, HttpContext httpContext)
    {
        var customer = SubscriptionIdentity.FromPrincipal(httpContext.User);
        if (customer is null)
        {
            return Results.Unauthorized();
        }

        var planHandle = request.ResolvePlanHandle();
        if (string.IsNullOrWhiteSpace(planHandle))
        {
            return Results.BadRequest(new { error = "planHandle is required." });
        }

        try
        {
            var result = await billingService.SubscribeAsync(customer, planHandle.Trim(), httpContext.RequestAborted);
            var subscription = SubscriptionDto.FromModel(result.Subscription);
            var response = new CreateSubscriptionResponse
            {
                CustomerId = result.CustomerId,
                CustomerReference = result.CustomerReference,
                AlreadyExisted = result.AlreadyExisted,
                SubscriptionId = subscription.Id,
                PlanHandle = subscription.PlanHandle,
                PlanName = subscription.PlanName,
                PriceInCents = subscription.PriceInCents,
                State = subscription.State,
                NextBillingDate = subscription.NextBillingDate,
                Subscription = subscription
            };

            if (result.AlreadyExisted)
            {
                return Results.Ok(response);
            }

            return Results.Created("api/my-subscriptions", response);
        }
        catch (SubscriptionPlanNotFoundException ex)
        {
            return Results.BadRequest(new { error = ex.Message });
        }
        catch (MaxioApiException ex)
        {
            _logger.LogWarning("Failed to create Maxio subscription for {CustomerReference} on plan {PlanHandle}: {Message}", customer.Reference, planHandle, ex.Message);
            return SubscriptionEndpointResults.FromMaxioException(ex);
        }
        catch (System.InvalidOperationException ex)
        {
            _logger.LogWarning("Maxio billing configuration is incomplete: {Message}", ex.Message);
            return SubscriptionEndpointResults.FromConfigurationError(ex);
        }
    }
}

public class CreateSubscriptionRequest : BaseRequest
{
    public string? PlanHandle { get; set; }
    public string? ProductHandle { get; set; }
    public string? Plan { get; set; }
    public string? Handle { get; set; }

    public string? ResolvePlanHandle()
    {
        if (!string.IsNullOrWhiteSpace(PlanHandle))
        {
            return PlanHandle;
        }

        if (!string.IsNullOrWhiteSpace(ProductHandle))
        {
            return ProductHandle;
        }

        if (!string.IsNullOrWhiteSpace(Plan))
        {
            return Plan;
        }

        return Handle;
    }
}

public class CreateSubscriptionResponse : BaseResponse
{
    public long CustomerId { get; set; }
    public string CustomerReference { get; set; } = string.Empty;
    public bool AlreadyExisted { get; set; }
    public long SubscriptionId { get; set; }
    public string PlanHandle { get; set; } = string.Empty;
    public string PlanName { get; set; } = string.Empty;
    public long PriceInCents { get; set; }
    public string State { get; set; } = string.Empty;
    public System.DateTimeOffset? NextBillingDate { get; set; }
    public SubscriptionDto Subscription { get; set; } = new();
}
