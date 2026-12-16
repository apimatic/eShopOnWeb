using System;
using System.Linq;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Errors;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Requests.Subscriptions;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>
/// Subscribes the signed-in shopper to a Maxio plan without card details.
/// </summary>
public class SubscribeEndpoint : IEndpoint<IResult, SubscribeRequest>
{
    private readonly MaxioAdvancedBillingClient _client;
    private readonly IHttpContextAccessor _httpContextAccessor;

    public SubscribeEndpoint(MaxioAdvancedBillingClient client, IHttpContextAccessor httpContextAccessor)
    {
        _client = client;
        _httpContextAccessor = httpContextAccessor;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
                [Authorize(AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async (SubscribeRequest request) =>
                {
                    return await HandleAsync(request);
                })
            .Produces<SubscribeResponse>()
            .WithTags("Subscriptions");
    }

    public async Task<IResult> HandleAsync(SubscribeRequest request)
    {
        var planHandle = request.PlanHandle ?? request.Handle ?? request.Plan;
        if (string.IsNullOrWhiteSpace(planHandle))
        {
            return MaxioResults.BadRequest("A plan handle is required.");
        }

        var context = _httpContextAccessor.HttpContext;
        var userName = MaxioHelpers.RequireUserName(context!);
        var cancellationToken = MaxioHelpers.GetCancellationToken(context);
        Product? plan = null;
        string? reference = null;

        try
        {
            var (plans, _) = await MaxioHelpers.ListPlansAsync(_client, cancellationToken);
            plan = plans.FirstOrDefault(product =>
                string.Equals(product.Handle, planHandle, StringComparison.Ordinal));

            if (plan is null || string.IsNullOrWhiteSpace(plan.Handle))
            {
                return MaxioResults.BadRequest($"Unknown plan handle '{planHandle}'.");
            }

            var site = await MaxioHelpers.ReadSiteAsync(_client, cancellationToken);
            var collectionMethod = MaxioHelpers.DetermineCollectionMethod(site);
            var customer = await MaxioHelpers.EnsureCustomerAsync(_client, userName, cancellationToken);
            reference = MaxioHelpers.BuildSubscriptionReference(userName, plan.Handle);

            var existing = await MaxioHelpers.TryFindSubscriptionAsync(_client, reference, cancellationToken);
            if (existing is not null
                && string.Equals(existing.Customer?.Reference, userName, StringComparison.Ordinal))
            {
                if (!string.Equals(existing.Product?.Handle, plan.Handle, StringComparison.Ordinal))
                {
                    return MaxioResults.Conflict(
                        $"The shopper already has a subscription reference for this plan on another plan ('{existing.Product?.Handle}').");
                }

                return Results.Ok(new SubscribeResponse
                {
                    Subscription = MaxioHelpers.MapSubscription(existing),
                    Created = false
                });
            }

            try
            {
                var response = await MaxioCall.ExecuteAsync<SubscriptionResponse, CreateSubscriptionError>(
                    () => _client.Subscriptions.CreateSubscription(
                        new CreateSubscriptionOperationRequest
                        {
                            Body = new CreateSubscriptionRequest
                            {
                                Subscription = new CreateSubscription
                                {
                                    ProductHandle = plan.Handle,
                                    CustomerId = customer.Id,
                                    PaymentCollectionMethod = collectionMethod,
                                    Reference = reference
                                }
                            }
                        },
                        cancellationToken: cancellationToken),
                    error => error.TryGetErrorListResponseModel(out var model)
                        ? MaxioHelpers.DescribeErrorList(model)
                        : null);

                var subscription = response.Subscription
                                   ?? throw new MaxioProviderException(null, "Maxio did not return the subscription.");

                return Results.Created(
                    $"api/subscriptions/{subscription.Id}",
                    new SubscribeResponse
                    {
                        Subscription = MaxioHelpers.MapSubscription(subscription),
                        Created = true
                    });
            }
            catch (MaxioProviderException exception) when (exception.StatusCode == 422)
            {
                var raced = await MaxioHelpers.TryFindSubscriptionAsync(_client, reference, cancellationToken);
                if (raced is not null
                    && string.Equals(raced.Customer?.Reference, userName, StringComparison.Ordinal))
                {
                    if (!string.Equals(raced.Product?.Handle, plan.Handle, StringComparison.Ordinal))
                    {
                        return MaxioResults.Conflict(
                            $"The shopper already has a subscription reference for this plan on another plan ('{raced.Product?.Handle}').");
                    }

                    return Results.Ok(new SubscribeResponse
                    {
                        Subscription = MaxioHelpers.MapSubscription(raced),
                        Created = false
                    });
                }

                throw;
            }
        }
        catch (MaxioProviderException exception) when (exception.StatusCode is null
                                                        && plan is not null
                                                        && reference is not null)
        {
            var settled = await MaxioHelpers.TryFindSubscriptionQuietAsync(
                _client, reference, cancellationToken);

            if (settled is not null
                && string.Equals(settled.Customer?.Reference, userName, StringComparison.Ordinal)
                && string.Equals(settled.Product?.Handle, plan.Handle, StringComparison.Ordinal))
            {
                return Results.Ok(new SubscribeResponse
                {
                    Subscription = MaxioHelpers.MapSubscription(settled),
                    Created = false
                });
            }

            return MaxioResults.FromException(exception);
        }
        catch (MaxioProviderException exception)
        {
            return MaxioResults.FromException(exception);
        }
    }
}
