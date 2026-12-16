using System;
using System.Linq;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Errors;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Models.Enums;
using MaxioAdvancedBilling.Requests.Subscriptions;
using MaxioAdvancedBilling.Requests.SubscriptionProducts;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>
/// Switches one of the signed-in shopper's Maxio subscriptions to another plan.
/// </summary>
public class SwitchPlanEndpoint : IEndpoint<IResult, SwitchPlanRequest>
{
    private readonly MaxioAdvancedBillingClient _client;
    private readonly IHttpContextAccessor _httpContextAccessor;

    public SwitchPlanEndpoint(MaxioAdvancedBillingClient client, IHttpContextAccessor httpContextAccessor)
    {
        _client = client;
        _httpContextAccessor = httpContextAccessor;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions/{subscriptionId}/switch",
                [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async (int subscriptionId, SwitchPlanBody body) =>
                {
                    return await HandleAsync(new SwitchPlanRequest(
                        subscriptionId,
                        body.PlanHandle ?? body.Handle ?? body.Plan));
                })
            .Produces<SubscriptionDto>()
            .WithTags("Subscriptions");
    }

    public async Task<IResult> HandleAsync(SwitchPlanRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.PlanHandle))
        {
            return MaxioResults.BadRequest("A plan handle is required.");
        }

        var context = _httpContextAccessor.HttpContext;
        var userName = MaxioHelpers.RequireUserName(context!);
        var cancellationToken = MaxioHelpers.GetCancellationToken(context);

        try
        {
            var (plans, _) = await MaxioHelpers.ListPlansAsync(_client, cancellationToken);
            var target = plans.FirstOrDefault(product =>
                string.Equals(product.Handle, request.PlanHandle, StringComparison.Ordinal));

            if (target is null || string.IsNullOrWhiteSpace(target.Handle))
            {
                return MaxioResults.BadRequest($"Unknown plan handle '{request.PlanHandle}'.");
            }

            var subscription = await MaxioHelpers.ReadOwnedSubscriptionAsync(
                _client, request.SubscriptionId, userName, cancellationToken);

            var canMigrate = subscription.State == SubscriptionState.Active
                             || subscription.State == SubscriptionState.Trialing;

            SubscriptionResponse response;
            if (canMigrate)
            {
                response = await MaxioCall.ExecuteAsync<SubscriptionResponse, MigrateSubscriptionProductError>(
                    () => _client.SubscriptionProducts.MigrateSubscriptionProduct(
                        new MigrateSubscriptionProductRequest
                        {
                            SubscriptionId = request.SubscriptionId,
                            Body = new SubscriptionProductMigrationRequest
                            {
                                Migration = new SubscriptionProductMigration
                                {
                                    ProductHandle = target.Handle,
                                    PreservePeriod = true
                                }
                            }
                        },
                        cancellationToken: cancellationToken),
                    error => error.TryGetErrorListResponseModel(out var model)
                        ? MaxioHelpers.DescribeErrorList(model)
                        : null);
            }
            else
            {
                response = await MaxioCall.ExecuteAsync<SubscriptionResponse, UpdateSubscriptionError>(
                    () => _client.Subscriptions.UpdateSubscription(
                        new UpdateSubscriptionOperationRequest
                        {
                            SubscriptionId = request.SubscriptionId,
                            Body = new UpdateSubscriptionRequest
                            {
                                Subscription = new UpdateSubscription
                                {
                                    ProductHandle = target.Handle
                                }
                            }
                        },
                        cancellationToken: cancellationToken),
                    error => error.TryGetErrorListResponseModel(out var model)
                        ? MaxioHelpers.DescribeErrorList(model)
                        : null);
            }

            var updated = response.Subscription
                          ?? throw new MaxioProviderException(null, "Maxio did not return the subscription.");

            return Results.Ok(MaxioHelpers.MapSubscription(updated));
        }
        catch (MaxioProviderException exception) when (exception.StatusCode is null)
        {
            var settled = await MaxioHelpers.TrySettleSubscriptionAsync(
                _client,
                request.SubscriptionId,
                subscription => string.Equals(
                    subscription.Product?.Handle,
                    request.PlanHandle,
                    StringComparison.Ordinal),
                cancellationToken);

            if (settled is not null)
            {
                return Results.Ok(MaxioHelpers.MapSubscription(settled));
            }

            return MaxioResults.FromException(exception);
        }
        catch (MaxioProviderException exception)
        {
            return MaxioResults.FromException(exception);
        }
    }
}
