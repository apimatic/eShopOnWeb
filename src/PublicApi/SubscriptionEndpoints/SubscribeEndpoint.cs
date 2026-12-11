using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;
using System.Security.Claims;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Subscriptions;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class SubscribeRequest : BaseRequest
{
    /// <summary>Handle of one of the plans returned by GET /api/subscription-plans.</summary>
    [Required]
    public string? PlanHandle { get; set; }

    /// <summary>Taken from the JWT, never from the body.</summary>
    [JsonIgnore]
    public string Username { get; set; } = string.Empty;
}

/// <summary>
/// Subscribes the authenticated user to a plan (idempotent: repeating the call returns the existing subscription).
/// </summary>
public class SubscribeEndpoint : IEndpoint<IResult, SubscribeRequest, ISubscriptionService>
{
    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async
            (SubscribeRequest request, ClaimsPrincipal user, ISubscriptionService service, CancellationToken ct) =>
            {
                request.Username = user.Identity?.Name ?? string.Empty;
                return await HandleAsync(request, service, ct);
            })
            .Produces<SubscribeResponse>(StatusCodes.Status201Created)
            .Produces<SubscribeResponse>(StatusCodes.Status200OK)
            .WithTags("SubscriptionEndpoints");
    }

    public Task<IResult> HandleAsync(SubscribeRequest request, ISubscriptionService service) =>
        HandleAsync(request, service, CancellationToken.None);

    public async Task<IResult> HandleAsync(SubscribeRequest request, ISubscriptionService service, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.Username))
            return Results.Unauthorized();
        if (string.IsNullOrWhiteSpace(request.PlanHandle))
            return Results.ValidationProblem(new Dictionary<string, string[]> { ["planHandle"] = new[] { "planHandle is required." } });

        try
        {
            var result = await service.SubscribeAsync(request.Username, request.PlanHandle.Trim(), ct);
            var response = new SubscribeResponse(request.CorrelationId())
            {
                Subscription = result.Subscription,
                AlreadySubscribed = result.AlreadySubscribed,
            };
            return result.AlreadySubscribed ? Results.Ok(response) : Results.Created("api/my-subscriptions", response);
        }
        catch (SubscriptionException ex)
        {
            return SubscriptionProblems.From(ex);
        }
    }
}

internal static class SubscriptionProblems
{
    public static IResult From(SubscriptionException ex) => ex.Kind switch
    {
        SubscriptionFailureKind.Rejected => Results.Problem(ex.Message, statusCode: StatusCodes.Status422UnprocessableEntity),
        SubscriptionFailureKind.Conflict => Results.Problem(ex.Message, statusCode: StatusCodes.Status409Conflict),
        _ => Results.Problem(ex.Message, statusCode: StatusCodes.Status502BadGateway),
    };
}
