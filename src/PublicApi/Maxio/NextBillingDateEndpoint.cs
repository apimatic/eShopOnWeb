using System;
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
/// Sets the date a Maxio subscription is next billed.
/// </summary>
public class NextBillingDateEndpoint : IEndpoint<IResult, NextBillingDateRequest>
{
    private readonly MaxioAdvancedBillingClient _client;
    private readonly IHttpContextAccessor _httpContextAccessor;

    public NextBillingDateEndpoint(MaxioAdvancedBillingClient client, IHttpContextAccessor httpContextAccessor)
    {
        _client = client;
        _httpContextAccessor = httpContextAccessor;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPut("api/admin/subscriptions/{subscriptionId}/next-billing-date",
                [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS, AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)] async (int subscriptionId, NextBillingDateBody body) =>
                {
                    var date = body.Date != default
                        ? body.Date
                        : body.NextBillingDate ?? body.NextBillingAt ?? default;

                    return await HandleAsync(new NextBillingDateRequest(subscriptionId, date));
                })
            .Produces<NextBillingDateResponse>()
            .WithTags("AdminSubscriptions");
    }

    public async Task<IResult> HandleAsync(NextBillingDateRequest request)
    {
        if (request.Date == default)
        {
            return MaxioResults.BadRequest("A next billing date is required.");
        }

        var cancellationToken = MaxioHelpers.GetCancellationToken(_httpContextAccessor.HttpContext);

        try
        {
            await MaxioHelpers.ReadSubscriptionAsync(_client, request.SubscriptionId, cancellationToken);

            var response = await MaxioCall.ExecuteAsync<SubscriptionResponse, UpdateSubscriptionError>(
                () => _client.Subscriptions.UpdateSubscription(
                    new UpdateSubscriptionOperationRequest
                    {
                        SubscriptionId = request.SubscriptionId,
                        Body = new UpdateSubscriptionRequest
                        {
                            Subscription = new UpdateSubscription
                            {
                                NextBillingAt = request.Date
                            }
                        }
                    },
                    cancellationToken: cancellationToken),
                error => error.TryGetErrorListResponseModel(out var model)
                    ? MaxioHelpers.DescribeErrorList(model)
                    : null);

            var subscription = response.Subscription
                               ?? throw new MaxioProviderException(null, "Maxio did not return the subscription.");

            return Results.Ok(new NextBillingDateResponse
            {
                SubscriptionId = request.SubscriptionId,
                NextBillingDate = subscription.CurrentPeriodEndsAt,
                State = subscription.State?.Value,
                ProductHandle = subscription.Product?.Handle
            });
        }
        catch (MaxioProviderException exception) when (exception.StatusCode is null)
        {
            var settled = await MaxioHelpers.TrySettleSubscriptionAsync(
                _client,
                request.SubscriptionId,
                subscription => subscription.CurrentPeriodEndsAt == request.Date,
                cancellationToken);

            if (settled is not null)
            {
                return Results.Ok(new NextBillingDateResponse
                {
                    SubscriptionId = request.SubscriptionId,
                    NextBillingDate = settled.CurrentPeriodEndsAt,
                    State = settled.State?.Value,
                    ProductHandle = settled.Product?.Handle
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
