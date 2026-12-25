using System;
using System.Diagnostics.CodeAnalysis;
using System.Threading.Tasks;
using MaxioAdvancedBilling.Core.ErrorResponse;
using MaxioAdvancedBilling.Core.Models;
using MaxioAdvancedBilling.Models;

namespace MaxioAdvancedBilling.Errors;

public sealed class CreateSubscriptionGroupError : ApiError
{
    private readonly Optional<SubscriptionGroupCreateErrorResponseCreateSubscriptionGroup> _subscriptionGroupCreateErrorResponseCreateSubscriptionGroupValue;

    private CreateSubscriptionGroupError(Optional<SubscriptionGroupCreateErrorResponseCreateSubscriptionGroup> subscriptionGroupCreateErrorResponseCreateSubscriptionGroupValue,
        Optional<RawError> fallback) : base(fallback)
    {
        _subscriptionGroupCreateErrorResponseCreateSubscriptionGroupValue =
            subscriptionGroupCreateErrorResponseCreateSubscriptionGroupValue;
    }

    private static CreateSubscriptionGroupError AsSubscriptionGroupCreateErrorResponseCreateSubscriptionGroup(SubscriptionGroupCreateErrorResponseCreateSubscriptionGroup value) =>
        new(Optional<SubscriptionGroupCreateErrorResponseCreateSubscriptionGroup>.Some(value), default);

    private static CreateSubscriptionGroupError AsFallback(RawError value) =>
        new(default, Optional<RawError>.Some(value));

    public bool TryGetSubscriptionGroupCreateErrorResponseCreateSubscriptionGroup([NotNullWhen(true)] out SubscriptionGroupCreateErrorResponseCreateSubscriptionGroup? value) =>
        _subscriptionGroupCreateErrorResponseCreateSubscriptionGroupValue.TryGetValue(out value);

    public TResult Match<TResult>(Func<SubscriptionGroupCreateErrorResponseCreateSubscriptionGroup, TResult> onSubscriptionGroupCreateErrorResponseCreateSubscriptionGroup,
        Func<RawError, TResult> otherwise) =>
        this switch
        {
            _ when TryGetSubscriptionGroupCreateErrorResponseCreateSubscriptionGroup(
                out var subscriptionGroupCreateErrorResponseCreateSubscriptionGroupValue) => onSubscriptionGroupCreateErrorResponseCreateSubscriptionGroup(
                subscriptionGroupCreateErrorResponseCreateSubscriptionGroupValue),
            _ when TryGetRawError(out var fallback) => otherwise(fallback),
            _ => throw new InvalidOperationException($"{nameof(CreateSubscriptionGroupError)} holds no value.")
        };

    public void Match(Action<SubscriptionGroupCreateErrorResponseCreateSubscriptionGroup> onSubscriptionGroupCreateErrorResponseCreateSubscriptionGroup,
        Action<RawError> otherwise)
    {
        if (TryGetSubscriptionGroupCreateErrorResponseCreateSubscriptionGroup(
            out var subscriptionGroupCreateErrorResponseCreateSubscriptionGroupValue)) onSubscriptionGroupCreateErrorResponseCreateSubscriptionGroup(
            subscriptionGroupCreateErrorResponseCreateSubscriptionGroupValue);
        else if (TryGetRawError(out var fallback)) otherwise(fallback);
        else throw new InvalidOperationException($"{nameof(CreateSubscriptionGroupError)} holds no value.");
    }

    private static Task<CreateSubscriptionGroupError> Create(FailedResponse response) =>
        response.StatusCode switch
        {
            422 => response.Json<SubscriptionGroupCreateErrorResponseCreateSubscriptionGroup>().As(
                AsSubscriptionGroupCreateErrorResponseCreateSubscriptionGroup),
            _ => response.RawBody().As(AsFallback)
        };

    internal static ApiErrorResponse<CreateSubscriptionGroupError> Response { get; } = new(Create);
}
