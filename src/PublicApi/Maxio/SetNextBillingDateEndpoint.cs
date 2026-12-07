using System;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.eShopWeb.Infrastructure.Data;
using MaxioAdvancedBilling.Core.Exceptions;
using MaxioAdvancedBilling.Models;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using MinimalApi.Endpoint;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

public class SetNextBillingDateEndpoint : IEndpoint<IResult, SetNextBillingDateCommand>
{
    private readonly MaxioApiService _api;
    private readonly MaxioClaimStore _claims;
    private readonly IHttpContextAccessor _http;

    public SetNextBillingDateEndpoint(
        MaxioApiService api,
        MaxioClaimStore claims,
        IHttpContextAccessor http)
    {
        _api = api;
        _claims = claims;
        _http = http;
    }

    public void AddRoute(IEndpointRouteBuilder app)
    {
        app.MapPut("api/admin/subscriptions/{subscriptionId:int}/next-billing-date",
                [Authorize(Roles = BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS,
                    AuthenticationSchemes = JwtBearerDefaults.AuthenticationScheme)]
                async (int subscriptionId, SetNextBillingDateRequest request) =>
                    await HandleAsync(new SetNextBillingDateCommand
                    {
                        SubscriptionId = subscriptionId,
                        Body = request
                    }))
            .Produces<SubscriptionDto>()
            .WithTags("AdminSubscriptionEndpoints");
    }

    public async Task<IResult> HandleAsync(SetNextBillingDateCommand command)
    {
        var ct = _http.HttpContext?.RequestAborted ?? default;

        if (!DateOnly.TryParseExact(command.Body.Date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
        {
            return MaxioResults.Error(
                StatusCodes.Status422UnprocessableEntity,
                "A billing date in YYYY-MM-DD format is required.");
        }

        var nextBillingAt = new DateTimeOffset(date.ToDateTime(new TimeOnly(12, 0)), TimeSpan.Zero);
        MaxioOperationClaim? claim = null;
        var claimKey = $"next-billing:{command.SubscriptionId}:{date:yyyy-MM-dd}";

        try
        {
            claim = await _claims.AcquireAsync(
                claimKey,
                TimeSpan.FromSeconds(30),
                command.SubscriptionId.ToString(),
                ct);

            var subscription = await _api.UpdateSubscriptionAsync(
                command.SubscriptionId,
                new UpdateSubscription { NextBillingAt = nextBillingAt },
                ct);

            await _claims.CompleteAsync(claim, command.SubscriptionId.ToString(), ct);
            return Results.Ok(MaxioMapping.ToSubscriptionDto(subscription));
        }
        catch (MaxioProviderException ex)
        {
            if (claim is not null)
            {
                await _claims.ReleaseAsync(claim, ct);
            }

            return MaxioResults.FromException(ex);
        }
        catch (SdkTimeoutException ex)
        {
            return await ReconcileAsync(claim, command.SubscriptionId, date, ct, ex);
        }
        catch (SdkConnectionException ex)
        {
            return await ReconcileAsync(claim, command.SubscriptionId, date, ct, ex);
        }
        catch (Exception ex)
        {
            if (claim is not null)
            {
                await _claims.ReleaseAsync(claim, ct);
            }

            return MaxioResults.FromException(ex);
        }
    }

    private async Task<IResult> ReconcileAsync(
        MaxioOperationClaim? claim,
        int subscriptionId,
        DateOnly date,
        CancellationToken ct,
        Exception failure)
    {
        if (claim is null)
        {
            return MaxioResults.FromException(failure);
        }

        try
        {
            var current = await _api.TryReadSubscriptionAsync(subscriptionId, ct);
            if (current?.CurrentPeriodEndsAt is not null
                && DateOnly.FromDateTime(current.CurrentPeriodEndsAt.Value.UtcDateTime) == date)
            {
                await _claims.CompleteAsync(claim, subscriptionId.ToString(), ct);
                return Results.Ok(MaxioMapping.ToSubscriptionDto(current));
            }
        }
        catch
        {
        }

        await _claims.MarkUnknownAsync(claim, subscriptionId.ToString(), ct);
        return MaxioResults.Error(StatusCodes.Status503ServiceUnavailable, "Maxio did not confirm the next billing date.");
    }
}
