using System;
using System.Diagnostics.CodeAnalysis;
using System.Threading.Tasks;
using MaxioAdvancedBilling.Core.ErrorResponse;
using MaxioAdvancedBilling.Core.Models;
using MaxioAdvancedBilling.Models;

namespace MaxioAdvancedBilling.Errors;

public sealed class ApplyCouponsToSubscriptionError : ApiError
{
    private readonly Optional<SubscriptionAddCouponErrorApplyCouponsToSubscription> _subscriptionAddCouponErrorApplyCouponsToSubscriptionValue;

    private ApplyCouponsToSubscriptionError(Optional<SubscriptionAddCouponErrorApplyCouponsToSubscription> subscriptionAddCouponErrorApplyCouponsToSubscriptionValue,
        Optional<RawError> fallback) : base(fallback)
    {
        _subscriptionAddCouponErrorApplyCouponsToSubscriptionValue =
            subscriptionAddCouponErrorApplyCouponsToSubscriptionValue;
    }

    private static ApplyCouponsToSubscriptionError AsSubscriptionAddCouponErrorApplyCouponsToSubscription(SubscriptionAddCouponErrorApplyCouponsToSubscription value) =>
        new(Optional<SubscriptionAddCouponErrorApplyCouponsToSubscription>.Some(value), default);

    private static ApplyCouponsToSubscriptionError AsFallback(RawError value) =>
        new(default, Optional<RawError>.Some(value));

    public bool TryGetSubscriptionAddCouponErrorApplyCouponsToSubscription([NotNullWhen(true)] out SubscriptionAddCouponErrorApplyCouponsToSubscription? value) =>
        _subscriptionAddCouponErrorApplyCouponsToSubscriptionValue.TryGetValue(out value);

    public TResult Match<TResult>(Func<SubscriptionAddCouponErrorApplyCouponsToSubscription, TResult> onSubscriptionAddCouponErrorApplyCouponsToSubscription,
        Func<RawError, TResult> otherwise) =>
        this switch
        {
            _ when TryGetSubscriptionAddCouponErrorApplyCouponsToSubscription(
                out var subscriptionAddCouponErrorApplyCouponsToSubscriptionValue) => onSubscriptionAddCouponErrorApplyCouponsToSubscription(
                subscriptionAddCouponErrorApplyCouponsToSubscriptionValue),
            _ when TryGetRawError(out var fallback) => otherwise(fallback),
            _ => throw new InvalidOperationException($"{nameof(ApplyCouponsToSubscriptionError)} holds no value.")
        };

    public void Match(Action<SubscriptionAddCouponErrorApplyCouponsToSubscription> onSubscriptionAddCouponErrorApplyCouponsToSubscription,
        Action<RawError> otherwise)
    {
        if (TryGetSubscriptionAddCouponErrorApplyCouponsToSubscription(
            out var subscriptionAddCouponErrorApplyCouponsToSubscriptionValue)) onSubscriptionAddCouponErrorApplyCouponsToSubscription(
            subscriptionAddCouponErrorApplyCouponsToSubscriptionValue);
        else if (TryGetRawError(out var fallback)) otherwise(fallback);
        else throw new InvalidOperationException($"{nameof(ApplyCouponsToSubscriptionError)} holds no value.");
    }

    private static Task<ApplyCouponsToSubscriptionError> Create(FailedResponse response) =>
        response.StatusCode switch
        {
            422 => response.Json<SubscriptionAddCouponErrorApplyCouponsToSubscription>().As(
                AsSubscriptionAddCouponErrorApplyCouponsToSubscription),
            _ => response.RawBody().As(AsFallback)
        };

    internal static ApiErrorResponse<ApplyCouponsToSubscriptionError> Response { get; } = new(Create);
}
