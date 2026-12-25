using System;
using System.Diagnostics.CodeAnalysis;
using System.Threading.Tasks;
using MaxioAdvancedBilling.Core.ErrorResponse;
using MaxioAdvancedBilling.Core.Models;
using MaxioAdvancedBilling.Models;

namespace MaxioAdvancedBilling.Errors;

public sealed class BulkUpdateSegmentsError : ApiError
{
    private readonly Optional<EventBasedBillingSegmentModel> _eventBasedBillingSegmentModelValue;

    private readonly Optional<RawError> _noContentValue;

    private BulkUpdateSegmentsError(Optional<EventBasedBillingSegmentModel> eventBasedBillingSegmentModelValue,
        Optional<RawError> noContentValue,
        Optional<RawError> fallback) : base(fallback)
    {
        _eventBasedBillingSegmentModelValue = eventBasedBillingSegmentModelValue;
        _noContentValue = noContentValue;
    }

    private static BulkUpdateSegmentsError AsEventBasedBillingSegmentModel(EventBasedBillingSegmentModel value) =>
        new(Optional<EventBasedBillingSegmentModel>.Some(value), default, default);

    private static BulkUpdateSegmentsError AsNoContent(RawError value) =>
        new(default, Optional<RawError>.Some(value), default);

    private static BulkUpdateSegmentsError AsFallback(RawError value) =>
        new(default, default, Optional<RawError>.Some(value));

    public bool TryGetEventBasedBillingSegmentModel([NotNullWhen(true)] out EventBasedBillingSegmentModel? value) =>
        _eventBasedBillingSegmentModelValue.TryGetValue(out value);

    public bool TryGetNoContent([NotNullWhen(true)] out RawError? value) => _noContentValue.TryGetValue(out value);

    public TResult Match<TResult>(Func<EventBasedBillingSegmentModel, TResult> onEventBasedBillingSegmentModel,
        Func<RawError, TResult> onNoContent,
        Func<RawError, TResult> otherwise) =>
        this switch
        {
            _ when TryGetEventBasedBillingSegmentModel(
                out var eventBasedBillingSegmentModelValue) => onEventBasedBillingSegmentModel(
                eventBasedBillingSegmentModelValue),
            _ when TryGetNoContent(out var noContentValue) => onNoContent(noContentValue),
            _ when TryGetRawError(out var fallback) => otherwise(fallback),
            _ => throw new InvalidOperationException($"{nameof(BulkUpdateSegmentsError)} holds no value.")
        };

    public void Match(Action<EventBasedBillingSegmentModel> onEventBasedBillingSegmentModel,
        Action<RawError> onNoContent,
        Action<RawError> otherwise)
    {
        if (TryGetEventBasedBillingSegmentModel(
            out var eventBasedBillingSegmentModelValue)) onEventBasedBillingSegmentModel(
            eventBasedBillingSegmentModelValue);
        else if (TryGetNoContent(out var noContentValue)) onNoContent(noContentValue);
        else if (TryGetRawError(out var fallback)) otherwise(fallback);
        else throw new InvalidOperationException($"{nameof(BulkUpdateSegmentsError)} holds no value.");
    }

    private static Task<BulkUpdateSegmentsError> Create(FailedResponse response) =>
        response.StatusCode switch
        {
            404 => response.RawBody().As(AsNoContent),
            422 => response.Json<EventBasedBillingSegmentModel>().As(AsEventBasedBillingSegmentModel),
            _ => response.RawBody().As(AsFallback)
        };

    internal static ApiErrorResponse<BulkUpdateSegmentsError> Response { get; } = new(Create);
}
