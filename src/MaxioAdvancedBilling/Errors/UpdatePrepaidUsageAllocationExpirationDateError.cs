using System;
using System.Diagnostics.CodeAnalysis;
using System.Threading.Tasks;
using MaxioAdvancedBilling.Core.ErrorResponse;
using MaxioAdvancedBilling.Core.Models;
using MaxioAdvancedBilling.Models;

namespace MaxioAdvancedBilling.Errors;

public sealed class UpdatePrepaidUsageAllocationExpirationDateError : ApiError
{
    private readonly Optional<RawError> _noContentValue;

    private readonly Optional<SubscriptionComponentAllocationErrorModel> _subscriptionComponentAllocationErrorModelValue;

    private UpdatePrepaidUsageAllocationExpirationDateError(Optional<RawError> noContentValue,
        Optional<SubscriptionComponentAllocationErrorModel> subscriptionComponentAllocationErrorModelValue,
        Optional<RawError> fallback) : base(fallback)
    {
        _noContentValue = noContentValue;
        _subscriptionComponentAllocationErrorModelValue = subscriptionComponentAllocationErrorModelValue;
    }

    private static UpdatePrepaidUsageAllocationExpirationDateError AsNoContent(RawError value) =>
        new(Optional<RawError>.Some(value), default, default);

    private static UpdatePrepaidUsageAllocationExpirationDateError AsSubscriptionComponentAllocationErrorModel(SubscriptionComponentAllocationErrorModel value) =>
        new(default, Optional<SubscriptionComponentAllocationErrorModel>.Some(value), default);

    private static UpdatePrepaidUsageAllocationExpirationDateError AsFallback(RawError value) =>
        new(default, default, Optional<RawError>.Some(value));

    public bool TryGetNoContent([NotNullWhen(true)] out RawError? value) => _noContentValue.TryGetValue(out value);

    public bool TryGetSubscriptionComponentAllocationErrorModel([NotNullWhen(true)] out SubscriptionComponentAllocationErrorModel? value) =>
        _subscriptionComponentAllocationErrorModelValue.TryGetValue(out value);

    public TResult Match<TResult>(Func<RawError, TResult> onNoContent,
        Func<SubscriptionComponentAllocationErrorModel, TResult> onSubscriptionComponentAllocationErrorModel,
        Func<RawError, TResult> otherwise) =>
        this switch
        {
            _ when TryGetNoContent(out var noContentValue) => onNoContent(noContentValue),
            _ when TryGetSubscriptionComponentAllocationErrorModel(
                out var subscriptionComponentAllocationErrorModelValue) => onSubscriptionComponentAllocationErrorModel(
                subscriptionComponentAllocationErrorModelValue),
            _ when TryGetRawError(out var fallback) => otherwise(fallback),
            _ => throw new InvalidOperationException(
                $"{nameof(UpdatePrepaidUsageAllocationExpirationDateError)} holds no value.")
        };

    public void Match(Action<RawError> onNoContent,
        Action<SubscriptionComponentAllocationErrorModel> onSubscriptionComponentAllocationErrorModel,
        Action<RawError> otherwise)
    {
        if (TryGetNoContent(out var noContentValue)) onNoContent(noContentValue);
        else if (TryGetSubscriptionComponentAllocationErrorModel(
            out var subscriptionComponentAllocationErrorModelValue)) onSubscriptionComponentAllocationErrorModel(
            subscriptionComponentAllocationErrorModelValue);
        else if (TryGetRawError(out var fallback)) otherwise(fallback);
        else throw new InvalidOperationException(
            $"{nameof(UpdatePrepaidUsageAllocationExpirationDateError)} holds no value.");
    }

    private static Task<UpdatePrepaidUsageAllocationExpirationDateError> Create(FailedResponse response) =>
        response.StatusCode switch
        {
            404 => response.RawBody().As(AsNoContent),
            422 => response.Json<SubscriptionComponentAllocationErrorModel>().As(
                AsSubscriptionComponentAllocationErrorModel),
            _ => response.RawBody().As(AsFallback)
        };

    internal static ApiErrorResponse<UpdatePrepaidUsageAllocationExpirationDateError> Response { get; } = new(Create);
}
