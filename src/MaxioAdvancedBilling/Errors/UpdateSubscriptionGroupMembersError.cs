using System;
using System.Diagnostics.CodeAnalysis;
using System.Threading.Tasks;
using MaxioAdvancedBilling.Core.ErrorResponse;
using MaxioAdvancedBilling.Core.Models;
using MaxioAdvancedBilling.Models;

namespace MaxioAdvancedBilling.Errors;

public sealed class UpdateSubscriptionGroupMembersError : ApiError
{
    private readonly Optional<SubscriptionGroupUpdateErrorResponseUpdateSubscriptionGroupMembers> _subscriptionGroupUpdateErrorResponseUpdateSubscriptionGroupMembersValue;

    private UpdateSubscriptionGroupMembersError(Optional<SubscriptionGroupUpdateErrorResponseUpdateSubscriptionGroupMembers> subscriptionGroupUpdateErrorResponseUpdateSubscriptionGroupMembersValue,
        Optional<RawError> fallback) : base(fallback)
    {
        _subscriptionGroupUpdateErrorResponseUpdateSubscriptionGroupMembersValue =
            subscriptionGroupUpdateErrorResponseUpdateSubscriptionGroupMembersValue;
    }

    private static UpdateSubscriptionGroupMembersError AsSubscriptionGroupUpdateErrorResponseUpdateSubscriptionGroupMembers(SubscriptionGroupUpdateErrorResponseUpdateSubscriptionGroupMembers value) =>
        new(Optional<SubscriptionGroupUpdateErrorResponseUpdateSubscriptionGroupMembers>.Some(value), default);

    private static UpdateSubscriptionGroupMembersError AsFallback(RawError value) =>
        new(default, Optional<RawError>.Some(value));

    public bool TryGetSubscriptionGroupUpdateErrorResponseUpdateSubscriptionGroupMembers([NotNullWhen(true)] out SubscriptionGroupUpdateErrorResponseUpdateSubscriptionGroupMembers? value) =>
        _subscriptionGroupUpdateErrorResponseUpdateSubscriptionGroupMembersValue.TryGetValue(out value);

    public TResult Match<TResult>(Func<SubscriptionGroupUpdateErrorResponseUpdateSubscriptionGroupMembers, TResult> onSubscriptionGroupUpdateErrorResponseUpdateSubscriptionGroupMembers,
        Func<RawError, TResult> otherwise) =>
        this switch
        {
            _ when TryGetSubscriptionGroupUpdateErrorResponseUpdateSubscriptionGroupMembers(
                out var subscriptionGroupUpdateErrorResponseUpdateSubscriptionGroupMembersValue) => onSubscriptionGroupUpdateErrorResponseUpdateSubscriptionGroupMembers(
                subscriptionGroupUpdateErrorResponseUpdateSubscriptionGroupMembersValue),
            _ when TryGetRawError(out var fallback) => otherwise(fallback),
            _ => throw new InvalidOperationException($"{nameof(UpdateSubscriptionGroupMembersError)} holds no value.")
        };

    public void Match(Action<SubscriptionGroupUpdateErrorResponseUpdateSubscriptionGroupMembers> onSubscriptionGroupUpdateErrorResponseUpdateSubscriptionGroupMembers,
        Action<RawError> otherwise)
    {
        if (TryGetSubscriptionGroupUpdateErrorResponseUpdateSubscriptionGroupMembers(
            out var subscriptionGroupUpdateErrorResponseUpdateSubscriptionGroupMembersValue)) onSubscriptionGroupUpdateErrorResponseUpdateSubscriptionGroupMembers(
            subscriptionGroupUpdateErrorResponseUpdateSubscriptionGroupMembersValue);
        else if (TryGetRawError(out var fallback)) otherwise(fallback);
        else throw new InvalidOperationException($"{nameof(UpdateSubscriptionGroupMembersError)} holds no value.");
    }

    private static Task<UpdateSubscriptionGroupMembersError> Create(FailedResponse response) =>
        response.StatusCode switch
        {
            422 => response.Json<SubscriptionGroupUpdateErrorResponseUpdateSubscriptionGroupMembers>().As(
                AsSubscriptionGroupUpdateErrorResponseUpdateSubscriptionGroupMembers),
            _ => response.RawBody().As(AsFallback)
        };

    internal static ApiErrorResponse<UpdateSubscriptionGroupMembersError> Response { get; } = new(Create);
}
