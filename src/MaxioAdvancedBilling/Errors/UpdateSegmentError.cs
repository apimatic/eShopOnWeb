using System;
using System.Diagnostics.CodeAnalysis;
using System.Threading.Tasks;
using MaxioAdvancedBilling.Core.ErrorResponse;
using MaxioAdvancedBilling.Core.Models;
using MaxioAdvancedBilling.Models;

namespace MaxioAdvancedBilling.Errors;

public sealed class UpdateSegmentError : ApiError
{
    private readonly Optional<EventBasedBillingSegmentErrorsModel> _eventBasedBillingSegmentErrorsModelValue;

    private readonly Optional<RawError> _noContentValue;

    private UpdateSegmentError(Optional<EventBasedBillingSegmentErrorsModel> eventBasedBillingSegmentErrorsModelValue,
        Optional<RawError> noContentValue,
        Optional<RawError> fallback) : base(fallback)
    {
        _eventBasedBillingSegmentErrorsModelValue = eventBasedBillingSegmentErrorsModelValue;
        _noContentValue = noContentValue;
    }

    private static UpdateSegmentError AsEventBasedBillingSegmentErrorsModel(EventBasedBillingSegmentErrorsModel value) =>
        new(Optional<EventBasedBillingSegmentErrorsModel>.Some(value), default, default);

    private static UpdateSegmentError AsNoContent(RawError value) =>
        new(default, Optional<RawError>.Some(value), default);

    private static UpdateSegmentError AsFallback(RawError value) =>
        new(default, default, Optional<RawError>.Some(value));

    public bool TryGetEventBasedBillingSegmentErrorsModel([NotNullWhen(true)] out EventBasedBillingSegmentErrorsModel? value) =>
        _eventBasedBillingSegmentErrorsModelValue.TryGetValue(out value);

    public bool TryGetNoContent([NotNullWhen(true)] out RawError? value) => _noContentValue.TryGetValue(out value);

    public TResult Match<TResult>(Func<EventBasedBillingSegmentErrorsModel, TResult> onEventBasedBillingSegmentErrorsModel,
        Func<RawError, TResult> onNoContent,
        Func<RawError, TResult> otherwise) =>
        this switch
        {
            _ when TryGetEventBasedBillingSegmentErrorsModel(
                out var eventBasedBillingSegmentErrorsModelValue) => onEventBasedBillingSegmentErrorsModel(
                eventBasedBillingSegmentErrorsModelValue),
            _ when TryGetNoContent(out var noContentValue) => onNoContent(noContentValue),
            _ when TryGetRawError(out var fallback) => otherwise(fallback),
            _ => throw new InvalidOperationException($"{nameof(UpdateSegmentError)} holds no value.")
        };

    public void Match(Action<EventBasedBillingSegmentErrorsModel> onEventBasedBillingSegmentErrorsModel,
        Action<RawError> onNoContent,
        Action<RawError> otherwise)
    {
        if (TryGetEventBasedBillingSegmentErrorsModel(
            out var eventBasedBillingSegmentErrorsModelValue)) onEventBasedBillingSegmentErrorsModel(
            eventBasedBillingSegmentErrorsModelValue);
        else if (TryGetNoContent(out var noContentValue)) onNoContent(noContentValue);
        else if (TryGetRawError(out var fallback)) otherwise(fallback);
        else throw new InvalidOperationException($"{nameof(UpdateSegmentError)} holds no value.");
    }

    private static Task<UpdateSegmentError> Create(FailedResponse response) =>
        response.StatusCode switch
        {
            404 => response.RawBody().As(AsNoContent),
            422 => response.Json<EventBasedBillingSegmentErrorsModel>().As(AsEventBasedBillingSegmentErrorsModel),
            _ => response.RawBody().As(AsFallback)
        };

    internal static ApiErrorResponse<UpdateSegmentError> Response { get; } = new(Create);
}
