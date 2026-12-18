using System;
using System.IO;
using System.Linq;
using System.Text.Json;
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

public class CreateSubscriptionEndpoint : IEndpoint<IResult, CreateSubscriptionRequest>
{
    private static readonly JsonSerializerOptions RequestJsonOptions = new(JsonSerializerDefaults.Web);
    private readonly IHttpContextAccessor _httpContextAccessor;
    private readonly ILogger<CreateSubscriptionEndpoint> _logger;

    public CreateSubscriptionEndpoint(
        IHttpContextAccessor httpContextAccessor,
        ILogger<CreateSubscriptionEndpoint> logger)
    {
        _httpContextAccessor = httpContextAccessor;
        _logger = logger;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            async (HttpContext httpContext, CancellationToken cancellationToken) =>
            {
                return await HandleHttpAsync(httpContext, cancellationToken);
            })
            .Accepts<CreateSubscriptionRequest>("application/json")
            .RequireAuthorization(new AuthorizeAttribute { AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme })
            .Produces<CreateSubscriptionResponse>(StatusCodes.Status201Created)
            .Produces<CreateSubscriptionResponse>(StatusCodes.Status200OK)
            .WithTags("SubscriptionEndpoints");
    }

    private async Task<IResult> HandleHttpAsync(HttpContext httpContext, CancellationToken cancellationToken)
    {
        CreateSubscriptionRequest request;
        try
        {
            request = await ReadRequestAsync(httpContext.Request, cancellationToken);
        }
        catch (BillingValidationException exception)
        {
            return SubscriptionEndpointHelper.MapException(exception, _logger);
        }

        return await HandleAsync(request, httpContext, cancellationToken);
    }

    private static async Task<CreateSubscriptionRequest> ReadRequestAsync(HttpRequest httpRequest, CancellationToken cancellationToken)
    {
        using var reader = new StreamReader(httpRequest.Body);
        var body = await reader.ReadToEndAsync(cancellationToken);
        if (string.IsNullOrWhiteSpace(body))
        {
            return new CreateSubscriptionRequest();
        }

        try
        {
            return JsonSerializer.Deserialize<CreateSubscriptionRequest>(body, RequestJsonOptions)
                ?? new CreateSubscriptionRequest();
        }
        catch (JsonException)
        {
            throw new BillingValidationException("Request body must be valid JSON.");
        }
    }

    public Task<IResult> HandleAsync(CreateSubscriptionRequest request)
    {
        var httpContext = _httpContextAccessor.HttpContext;
        var cancellationToken = httpContext?.RequestAborted ?? CancellationToken.None;
        return HandleAsync(request, httpContext, cancellationToken);
    }

    private async Task<IResult> HandleAsync(
        CreateSubscriptionRequest request,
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
            var billingService = httpContext.RequestServices.GetRequiredService<IMaxioBillingService>();

            var shopper = await SubscriptionEndpointHelper.ResolveShopperAsync(httpContext.User, userManager);
            if (shopper == null)
            {
                return Results.Unauthorized();
            }

            var headerIdempotencyKey = httpContext.Request.Headers["Idempotency-Key"].FirstOrDefault();
            var idempotencyKey = !string.IsNullOrWhiteSpace(headerIdempotencyKey)
                ? headerIdempotencyKey
                : request.ResolveIdempotencyKey();

            var command = new SubscribeCommand(
                shopper.CustomerReference,
                shopper.Email,
                shopper.DisplayName,
                request.ResolveProductHandle(),
                idempotencyKey);

            var subscription = await billingService.SubscribeAsync(command, cancellationToken);
            var response = new CreateSubscriptionResponse
            {
                Subscription = SubscriptionDtoMapper.Map(subscription)
            };

            if (subscription.AlreadySubscribed)
            {
                return Results.Ok(response);
            }

            return Results.Created($"api/subscriptions/{subscription.Id}", response);
        }
        catch (Exception exception) when (exception is BillingValidationException or BillingConfigurationException or MaxioApiException)
        {
            return SubscriptionEndpointHelper.MapException(exception, _logger);
        }
    }
}
