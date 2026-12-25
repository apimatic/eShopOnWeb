using System;
using System.Diagnostics.CodeAnalysis;
using System.Threading.Tasks;
using MaxioAdvancedBilling.Core.ErrorResponse;
using MaxioAdvancedBilling.Core.Models;
using MaxioAdvancedBilling.Models;

namespace MaxioAdvancedBilling.Errors;

public sealed class ListMrrPerSubscriptionError : ApiError
{
    private readonly Optional<SubscriptionsMrrErrorResponseListMrrPerSubscription> _subscriptionsMrrErrorResponseListMrrPerSubscriptionValue;

    private ListMrrPerSubscriptionError(Optional<SubscriptionsMrrErrorResponseListMrrPerSubscription> subscriptionsMrrErrorResponseListMrrPerSubscriptionValue,
        Optional<RawError> fallback) : base(fallback)
    {
        _subscriptionsMrrErrorResponseListMrrPerSubscriptionValue =
            subscriptionsMrrErrorResponseListMrrPerSubscriptionValue;
    }

    private static ListMrrPerSubscriptionError AsSubscriptionsMrrErrorResponseListMrrPerSubscription(SubscriptionsMrrErrorResponseListMrrPerSubscription value) =>
        new(Optional<SubscriptionsMrrErrorResponseListMrrPerSubscription>.Some(value), default);

    private static ListMrrPerSubscriptionError AsFallback(RawError value) =>
        new(default, Optional<RawError>.Some(value));

    public bool TryGetSubscriptionsMrrErrorResponseListMrrPerSubscription([NotNullWhen(true)] out SubscriptionsMrrErrorResponseListMrrPerSubscription? value) =>
        _subscriptionsMrrErrorResponseListMrrPerSubscriptionValue.TryGetValue(out value);

    public TResult Match<TResult>(Func<SubscriptionsMrrErrorResponseListMrrPerSubscription, TResult> onSubscriptionsMrrErrorResponseListMrrPerSubscription,
        Func<RawError, TResult> otherwise) =>
        this switch
        {
            _ when TryGetSubscriptionsMrrErrorResponseListMrrPerSubscription(
                out var subscriptionsMrrErrorResponseListMrrPerSubscriptionValue) => onSubscriptionsMrrErrorResponseListMrrPerSubscription(
                subscriptionsMrrErrorResponseListMrrPerSubscriptionValue),
            _ when TryGetRawError(out var fallback) => otherwise(fallback),
            _ => throw new InvalidOperationException($"{nameof(ListMrrPerSubscriptionError)} holds no value.")
        };

    public void Match(Action<SubscriptionsMrrErrorResponseListMrrPerSubscription> onSubscriptionsMrrErrorResponseListMrrPerSubscription,
        Action<RawError> otherwise)
    {
        if (TryGetSubscriptionsMrrErrorResponseListMrrPerSubscription(
            out var subscriptionsMrrErrorResponseListMrrPerSubscriptionValue)) onSubscriptionsMrrErrorResponseListMrrPerSubscription(
            subscriptionsMrrErrorResponseListMrrPerSubscriptionValue);
        else if (TryGetRawError(out var fallback)) otherwise(fallback);
        else throw new InvalidOperationException($"{nameof(ListMrrPerSubscriptionError)} holds no value.");
    }

    private static Task<ListMrrPerSubscriptionError> Create(FailedResponse response) =>
        response.StatusCode switch
        {
            400 => response.Json<SubscriptionsMrrErrorResponseListMrrPerSubscription>().As(
                AsSubscriptionsMrrErrorResponseListMrrPerSubscription),
            _ => response.RawBody().As(AsFallback)
        };

    internal static ApiErrorResponse<ListMrrPerSubscriptionError> Response { get; } = new(Create);
}
