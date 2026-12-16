using System;
using System.Threading;
using System.Threading.Tasks;
using MaxioAdvancedBilling;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Errors;
using MaxioAdvancedBilling.Models;
using MaxioAdvancedBilling.Models.Enums;
using MaxioAdvancedBilling.Requests.Subscriptions;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.eShopWeb.PublicApi.Maxio;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public sealed class SubscribeRequest
{
    public string? PlanHandle { get; set; }
}

/// <summary>
/// Subscribes the signed-in shopper to a Maxio plan without collecting card details.
/// </summary>
public class SubscribeEndpoint : IEndpoint<IResult, SubscribeRequest>
{
    private readonly MaxioAdvancedBillingClient _client;
    private readonly MaxioBillingService _billing;
    private readonly MaxioClaimStore _claims;

    public SubscribeEndpoint(
        MaxioAdvancedBillingClient client,
        MaxioBillingService billing,
        MaxioClaimStore claims)
    {
        _client = client;
        _billing = billing;
        _claims = claims;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPost("api/subscriptions",
            async (SubscribeRequest request, CancellationToken cancellationToken) =>
                await HandleAsync(request, cancellationToken))
            .Produces<SubscriptionDto>()
            .WithTags("SubscriptionEndpoints")
            .RequireAuthorization(new AuthorizeAttribute { AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme });
    }

    public Task<IResult> HandleAsync(SubscribeRequest request) =>
        HandleAsync(request, CancellationToken.None);

    public async Task<IResult> HandleAsync(SubscribeRequest request, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(request.PlanHandle))
        {
            return MaxioResults.Fail(400, "planHandle is required.");
        }

        try
        {
            var shopper = await _billing.GetShopperAsync(cancellationToken);
            var plan = await _billing.FindPlanByHandleAsync(request.PlanHandle.Trim(), cancellationToken);
            if (plan is null)
            {
                return MaxioResults.Fail(400, $"Plan '{request.PlanHandle}' is not available.");
            }

            var customer = await _billing.ResolveCustomerAsync(shopper, cancellationToken);
            if (customer.Id is null)
            {
                return MaxioResults.Fail(502, "Maxio did not return the customer id.");
            }

            var site = await _billing.ReadSiteAsync(cancellationToken);
            var collectionMethod = site.RelationshipInvoicingEnabled == true
                ? CollectionMethod.Remittance
                : CollectionMethod.Invoice;

            var claimKey = MaxioClaimStore.ComputeKey(
                "subscriptions.create", shopper.Key, plan.Handle);
            var claim = await _claims.AcquireAsync(claimKey, "subscriptions.create", cancellationToken);
            if (!claim.Acquired)
            {
                return MaxioResults.Fail(409,
                    claim.ExistingResult is null
                        ? "This subscription request is already being processed."
                        : "This subscription request has already been processed.");
            }

            var reference = $"eshop-{claimKey[..32]}";

            try
            {
                var response = await _client.Subscriptions.CreateSubscription(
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
                    requestOptions: MaxioRequestOptions.NoRetries, cancellationToken: cancellationToken);

                var subscription = response.Subscription
                    ?? throw new InvalidOperationException("Maxio returned no subscription.");

                await _claims.CompleteAsync(claimKey, subscription.Id?.ToString(), cancellationToken);
                return Results.Created(
                    $"/api/subscriptions/{subscription.Id}",
                    MaxioDtos.ToSubscription(subscription));
            }
            catch (ApiException<CreateSubscriptionError> exception)
            {
                await _claims.ReleaseAsync(claimKey, cancellationToken);
                return exception.Error.TryGetErrorListResponseModel(out var body)
                    ? MaxioResults.ProviderFailure(exception.StatusCode, MaxioResults.Describe(body))
                    : MaxioResults.FromException(exception);
            }
            catch (SdkConnectionException)
            {
                var found = await TryFindByReferenceAsync(reference, cancellationToken);
                if (found is not null)
                {
                    await _claims.CompleteAsync(claimKey, found.Id?.ToString(), cancellationToken);
                    return Results.Ok(MaxioDtos.ToSubscription(found));
                }

                return MaxioResults.Fail(502,
                    "Maxio did not confirm the subscription. The request may still be processed.");
            }
            catch (Exception exception)
            {
                await _claims.ReleaseAsync(claimKey, cancellationToken);
                return MaxioResults.FromException(exception);
            }
        }
        catch (Exception exception)
        {
            return MaxioResults.FromException(exception);
        }
    }

    private async Task<Subscription?> TryFindByReferenceAsync(string reference, CancellationToken cancellationToken)
    {
        try
        {
            var response = await _client.Subscriptions.FindSubscription(
                new FindSubscriptionRequest { Reference = reference },
                cancellationToken: cancellationToken);
            return response.Subscription;
        }
        catch (Exception)
        {
            return null;
        }
    }
}
