using System;
using System.Diagnostics.CodeAnalysis;
using System.Threading.Tasks;
using MaxioAdvancedBilling.Core.ErrorResponse;
using MaxioAdvancedBilling.Core.Models;
using MaxioAdvancedBilling.Models;

namespace MaxioAdvancedBilling.Errors;

public sealed class RemoveCouponFromSubscriptionError : ApiError
{
    private readonly Optional<SubscriptionRemoveCouponErrorsRemoveCouponFromSubscription> _subscriptionRemoveCouponErrorsRemoveCouponFromSubscriptionValue;

    private RemoveCouponFromSubscriptionError(Optional<SubscriptionRemoveCouponErrorsRemoveCouponFromSubscription> subscriptionRemoveCouponErrorsRemoveCouponFromSubscriptionValue,
        Optional<RawError> fallback) : base(fallback)
    {
        _subscriptionRemoveCouponErrorsRemoveCouponFromSubscriptionValue =
            subscriptionRemoveCouponErrorsRemoveCouponFromSubscriptionValue;
    }

    private static RemoveCouponFromSubscriptionError AsSubscriptionRemoveCouponErrorsRemoveCouponFromSubscription(SubscriptionRemoveCouponErrorsRemoveCouponFromSubscription value) =>
        new(Optional<SubscriptionRemoveCouponErrorsRemoveCouponFromSubscription>.Some(value), default);

    private static RemoveCouponFromSubscriptionError AsFallback(RawError value) =>
        new(default, Optional<RawError>.Some(value));

    public bool TryGetSubscriptionRemoveCouponErrorsRemoveCouponFromSubscription([NotNullWhen(true)] out SubscriptionRemoveCouponErrorsRemoveCouponFromSubscription? value) =>
        _subscriptionRemoveCouponErrorsRemoveCouponFromSubscriptionValue.TryGetValue(out value);

    public TResult Match<TResult>(Func<SubscriptionRemoveCouponErrorsRemoveCouponFromSubscription, TResult> onSubscriptionRemoveCouponErrorsRemoveCouponFromSubscription,
        Func<RawError, TResult> otherwise) =>
        this switch
        {
            _ when TryGetSubscriptionRemoveCouponErrorsRemoveCouponFromSubscription(
                out var subscriptionRemoveCouponErrorsRemoveCouponFromSubscriptionValue) => onSubscriptionRemoveCouponErrorsRemoveCouponFromSubscription(
                subscriptionRemoveCouponErrorsRemoveCouponFromSubscriptionValue),
            _ when TryGetRawError(out var fallback) => otherwise(fallback),
            _ => throw new InvalidOperationException($"{nameof(RemoveCouponFromSubscriptionError)} holds no value.")
        };

    public void Match(Action<SubscriptionRemoveCouponErrorsRemoveCouponFromSubscription> onSubscriptionRemoveCouponErrorsRemoveCouponFromSubscription,
        Action<RawError> otherwise)
    {
        if (TryGetSubscriptionRemoveCouponErrorsRemoveCouponFromSubscription(
            out var subscriptionRemoveCouponErrorsRemoveCouponFromSubscriptionValue)) onSubscriptionRemoveCouponErrorsRemoveCouponFromSubscription(
            subscriptionRemoveCouponErrorsRemoveCouponFromSubscriptionValue);
        else if (TryGetRawError(out var fallback)) otherwise(fallback);
        else throw new InvalidOperationException($"{nameof(RemoveCouponFromSubscriptionError)} holds no value.");
    }

    private static Task<RemoveCouponFromSubscriptionError> Create(FailedResponse response) =>
        response.StatusCode switch
        {
            422 => response.Json<SubscriptionRemoveCouponErrorsRemoveCouponFromSubscription>().As(
                AsSubscriptionRemoveCouponErrorsRemoveCouponFromSubscription),
            _ => response.RawBody().As(AsFallback)
        };

    internal static ApiErrorResponse<RemoveCouponFromSubscriptionError> Response { get; } = new(Create);
}
