using System;
using System.Diagnostics.CodeAnalysis;
using System.Threading.Tasks;
using MaxioAdvancedBilling.Core.ErrorResponse;
using MaxioAdvancedBilling.Core.Models;
using MaxioAdvancedBilling.Models;

namespace MaxioAdvancedBilling.Errors;

public sealed class BulkUpdateSubscriptionComponentsPricePointsError : ApiError
{
    private readonly Optional<ComponentPricePointErrorBulkUpdateSubscriptionComponentsPricePoints> _componentPricePointErrorBulkUpdateSubscriptionComponentsPricePointsValue;

    private BulkUpdateSubscriptionComponentsPricePointsError(Optional<ComponentPricePointErrorBulkUpdateSubscriptionComponentsPricePoints> componentPricePointErrorBulkUpdateSubscriptionComponentsPricePointsValue,
        Optional<RawError> fallback) : base(fallback)
    {
        _componentPricePointErrorBulkUpdateSubscriptionComponentsPricePointsValue =
            componentPricePointErrorBulkUpdateSubscriptionComponentsPricePointsValue;
    }

    private static BulkUpdateSubscriptionComponentsPricePointsError AsComponentPricePointErrorBulkUpdateSubscriptionComponentsPricePoints(ComponentPricePointErrorBulkUpdateSubscriptionComponentsPricePoints value) =>
        new(Optional<ComponentPricePointErrorBulkUpdateSubscriptionComponentsPricePoints>.Some(value), default);

    private static BulkUpdateSubscriptionComponentsPricePointsError AsFallback(RawError value) =>
        new(default, Optional<RawError>.Some(value));

    public bool TryGetComponentPricePointErrorBulkUpdateSubscriptionComponentsPricePoints([NotNullWhen(true)] out ComponentPricePointErrorBulkUpdateSubscriptionComponentsPricePoints? value) =>
        _componentPricePointErrorBulkUpdateSubscriptionComponentsPricePointsValue.TryGetValue(out value);

    public TResult Match<TResult>(Func<ComponentPricePointErrorBulkUpdateSubscriptionComponentsPricePoints, TResult> onComponentPricePointErrorBulkUpdateSubscriptionComponentsPricePoints,
        Func<RawError, TResult> otherwise) =>
        this switch
        {
            _ when TryGetComponentPricePointErrorBulkUpdateSubscriptionComponentsPricePoints(
                out var componentPricePointErrorBulkUpdateSubscriptionComponentsPricePointsValue) => onComponentPricePointErrorBulkUpdateSubscriptionComponentsPricePoints(
                componentPricePointErrorBulkUpdateSubscriptionComponentsPricePointsValue),
            _ when TryGetRawError(out var fallback) => otherwise(fallback),
            _ => throw new InvalidOperationException(
                $"{nameof(BulkUpdateSubscriptionComponentsPricePointsError)} holds no value.")
        };

    public void Match(Action<ComponentPricePointErrorBulkUpdateSubscriptionComponentsPricePoints> onComponentPricePointErrorBulkUpdateSubscriptionComponentsPricePoints,
        Action<RawError> otherwise)
    {
        if (TryGetComponentPricePointErrorBulkUpdateSubscriptionComponentsPricePoints(
            out var componentPricePointErrorBulkUpdateSubscriptionComponentsPricePointsValue)) onComponentPricePointErrorBulkUpdateSubscriptionComponentsPricePoints(
            componentPricePointErrorBulkUpdateSubscriptionComponentsPricePointsValue);
        else if (TryGetRawError(out var fallback)) otherwise(fallback);
        else throw new InvalidOperationException(
            $"{nameof(BulkUpdateSubscriptionComponentsPricePointsError)} holds no value.");
    }

    private static Task<BulkUpdateSubscriptionComponentsPricePointsError> Create(FailedResponse response) =>
        response.StatusCode switch
        {
            422 => response.Json<ComponentPricePointErrorBulkUpdateSubscriptionComponentsPricePoints>().As(
                AsComponentPricePointErrorBulkUpdateSubscriptionComponentsPricePoints),
            _ => response.RawBody().As(AsFallback)
        };

    internal static ApiErrorResponse<BulkUpdateSubscriptionComponentsPricePointsError> Response { get; } = new(Create);
}
