using System.IO;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.SubscriptionBilling;
using Microsoft.eShopWeb.Infrastructure.Identity;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Subscribes the authenticated shopper to a Maxio subscription plan.
/// </summary>
public class CreateSubscriptionEndpoint : IEndpoint<IResult, CreateSubscriptionRequest, ISubscriptionBillingService>
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private readonly IHttpContextAccessor _httpContextAccessor;
    private readonly UserManager<ApplicationUser> _userManager;

    public CreateSubscriptionEndpoint(
        IHttpContextAccessor httpContextAccessor,
        UserManager<ApplicationUser> userManager)
    {
        _httpContextAccessor = httpContextAccessor;
        _userManager = userManager;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async (
                HttpContext httpContext,
                ISubscriptionBillingService billingService) =>
            {
                CreateSubscriptionRequest request;
                try
                {
                    request = await ReadRequestAsync(httpContext.Request, httpContext.RequestAborted);
                }
                catch (JsonException)
                {
                    return SubscriptionEndpointHelpers.BadRequest("Request body is not valid JSON.");
                }

                return await HandleAsync(request, billingService);
            })
            .Produces<CreateSubscriptionResponse>(StatusCodes.Status201Created)
            .Produces<CreateSubscriptionResponse>(StatusCodes.Status200OK)
            .WithTags("SubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(CreateSubscriptionRequest request, ISubscriptionBillingService billingService)
    {
        var httpContext = _httpContextAccessor.HttpContext;
        if (httpContext is null)
        {
            return SubscriptionEndpointHelpers.Unauthorized("The request is not authenticated.");
        }

        var profile = await SubscriptionEndpointHelpers.ResolveCustomerProfileAsync(
            httpContext.User,
            _userManager,
            httpContext.RequestAborted);
        if (profile is null)
        {
            return SubscriptionEndpointHelpers.Unauthorized("The authenticated user could not be resolved.");
        }

        var planHandle = request.PlanHandle ?? request.ProductHandle;
        var planId = request.PlanId ?? request.ProductId;

        try
        {
            var outcome = await billingService.SubscribeAsync(
                profile,
                planHandle,
                planId,
                httpContext.RequestAborted);

            var response = new CreateSubscriptionResponse
            {
                Subscription = outcome.Subscription.ToDto(),
                Created = !outcome.AlreadyExisted
            };

            return outcome.AlreadyExisted
                ? Results.Ok(response)
                : Results.Created("api/my-subscriptions", response);
        }
        catch (BillingException exception)
        {
            return SubscriptionEndpointHelpers.ToErrorResult(exception);
        }
    }

    private static async Task<CreateSubscriptionRequest> ReadRequestAsync(
        HttpRequest request,
        CancellationToken cancellationToken)
    {
        using var reader = new StreamReader(request.Body, Encoding.UTF8);
        var body = await reader.ReadToEndAsync(cancellationToken);
        if (string.IsNullOrWhiteSpace(body))
        {
            return new CreateSubscriptionRequest();
        }

        return JsonSerializer.Deserialize<CreateSubscriptionRequest>(body, JsonOptions)
            ?? new CreateSubscriptionRequest();
    }
}
