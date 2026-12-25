using System;
using System.Diagnostics.CodeAnalysis;
using System.Threading.Tasks;
using MaxioAdvancedBilling.Core.ErrorResponse;
using MaxioAdvancedBilling.Core.Models;
using MaxioAdvancedBilling.Models;

namespace MaxioAdvancedBilling.Errors;

public sealed class SignupWithSubscriptionGroupError : ApiError
{
    private readonly Optional<SubscriptionGroupSignupErrorResponseSignupWithSubscriptionGroup> _subscriptionGroupSignupErrorResponseSignupWithSubscriptionGroupValue;

    private SignupWithSubscriptionGroupError(Optional<SubscriptionGroupSignupErrorResponseSignupWithSubscriptionGroup> subscriptionGroupSignupErrorResponseSignupWithSubscriptionGroupValue,
        Optional<RawError> fallback) : base(fallback)
    {
        _subscriptionGroupSignupErrorResponseSignupWithSubscriptionGroupValue =
            subscriptionGroupSignupErrorResponseSignupWithSubscriptionGroupValue;
    }

    private static SignupWithSubscriptionGroupError AsSubscriptionGroupSignupErrorResponseSignupWithSubscriptionGroup(SubscriptionGroupSignupErrorResponseSignupWithSubscriptionGroup value) =>
        new(Optional<SubscriptionGroupSignupErrorResponseSignupWithSubscriptionGroup>.Some(value), default);

    private static SignupWithSubscriptionGroupError AsFallback(RawError value) =>
        new(default, Optional<RawError>.Some(value));

    public bool TryGetSubscriptionGroupSignupErrorResponseSignupWithSubscriptionGroup([NotNullWhen(true)] out SubscriptionGroupSignupErrorResponseSignupWithSubscriptionGroup? value) =>
        _subscriptionGroupSignupErrorResponseSignupWithSubscriptionGroupValue.TryGetValue(out value);

    public TResult Match<TResult>(Func<SubscriptionGroupSignupErrorResponseSignupWithSubscriptionGroup, TResult> onSubscriptionGroupSignupErrorResponseSignupWithSubscriptionGroup,
        Func<RawError, TResult> otherwise) =>
        this switch
        {
            _ when TryGetSubscriptionGroupSignupErrorResponseSignupWithSubscriptionGroup(
                out var subscriptionGroupSignupErrorResponseSignupWithSubscriptionGroupValue) => onSubscriptionGroupSignupErrorResponseSignupWithSubscriptionGroup(
                subscriptionGroupSignupErrorResponseSignupWithSubscriptionGroupValue),
            _ when TryGetRawError(out var fallback) => otherwise(fallback),
            _ => throw new InvalidOperationException($"{nameof(SignupWithSubscriptionGroupError)} holds no value.")
        };

    public void Match(Action<SubscriptionGroupSignupErrorResponseSignupWithSubscriptionGroup> onSubscriptionGroupSignupErrorResponseSignupWithSubscriptionGroup,
        Action<RawError> otherwise)
    {
        if (TryGetSubscriptionGroupSignupErrorResponseSignupWithSubscriptionGroup(
            out var subscriptionGroupSignupErrorResponseSignupWithSubscriptionGroupValue)) onSubscriptionGroupSignupErrorResponseSignupWithSubscriptionGroup(
            subscriptionGroupSignupErrorResponseSignupWithSubscriptionGroupValue);
        else if (TryGetRawError(out var fallback)) otherwise(fallback);
        else throw new InvalidOperationException($"{nameof(SignupWithSubscriptionGroupError)} holds no value.");
    }

    private static Task<SignupWithSubscriptionGroupError> Create(FailedResponse response) =>
        response.StatusCode switch
        {
            422 => response.Json<SubscriptionGroupSignupErrorResponseSignupWithSubscriptionGroup>().As(
                AsSubscriptionGroupSignupErrorResponseSignupWithSubscriptionGroup),
            _ => response.RawBody().As(AsFallback)
        };

    internal static ApiErrorResponse<SignupWithSubscriptionGroupError> Response { get; } = new(Create);
}
