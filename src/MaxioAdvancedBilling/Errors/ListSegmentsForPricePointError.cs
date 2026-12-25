using System;
using System.Diagnostics.CodeAnalysis;
using System.Threading.Tasks;
using MaxioAdvancedBilling.Core.ErrorResponse;
using MaxioAdvancedBilling.Core.Models;
using MaxioAdvancedBilling.Models;

namespace MaxioAdvancedBilling.Errors;

public sealed class ListSegmentsForPricePointError : ApiError
{
    private readonly Optional<EventBasedBillingListSegmentsErrorsListSegmentsForPricePoint> _eventBasedBillingListSegmentsErrorsListSegmentsForPricePointValue;

    private readonly Optional<RawError> _noContentValue;

    private ListSegmentsForPricePointError(Optional<EventBasedBillingListSegmentsErrorsListSegmentsForPricePoint> eventBasedBillingListSegmentsErrorsListSegmentsForPricePointValue,
        Optional<RawError> noContentValue,
        Optional<RawError> fallback) : base(fallback)
    {
        _eventBasedBillingListSegmentsErrorsListSegmentsForPricePointValue =
            eventBasedBillingListSegmentsErrorsListSegmentsForPricePointValue;
        _noContentValue = noContentValue;
    }

    private static ListSegmentsForPricePointError AsEventBasedBillingListSegmentsErrorsListSegmentsForPricePoint(EventBasedBillingListSegmentsErrorsListSegmentsForPricePoint value) =>
        new(Optional<EventBasedBillingListSegmentsErrorsListSegmentsForPricePoint>.Some(value), default, default);

    private static ListSegmentsForPricePointError AsNoContent(RawError value) =>
        new(default, Optional<RawError>.Some(value), default);

    private static ListSegmentsForPricePointError AsFallback(RawError value) =>
        new(default, default, Optional<RawError>.Some(value));

    public bool TryGetEventBasedBillingListSegmentsErrorsListSegmentsForPricePoint([NotNullWhen(true)] out EventBasedBillingListSegmentsErrorsListSegmentsForPricePoint? value) =>
        _eventBasedBillingListSegmentsErrorsListSegmentsForPricePointValue.TryGetValue(out value);

    public bool TryGetNoContent([NotNullWhen(true)] out RawError? value) => _noContentValue.TryGetValue(out value);

    public TResult Match<TResult>(Func<EventBasedBillingListSegmentsErrorsListSegmentsForPricePoint, TResult> onEventBasedBillingListSegmentsErrorsListSegmentsForPricePoint,
        Func<RawError, TResult> onNoContent,
        Func<RawError, TResult> otherwise) =>
        this switch
        {
            _ when TryGetEventBasedBillingListSegmentsErrorsListSegmentsForPricePoint(
                out var eventBasedBillingListSegmentsErrorsListSegmentsForPricePointValue) => onEventBasedBillingListSegmentsErrorsListSegmentsForPricePoint(
                eventBasedBillingListSegmentsErrorsListSegmentsForPricePointValue),
            _ when TryGetNoContent(out var noContentValue) => onNoContent(noContentValue),
            _ when TryGetRawError(out var fallback) => otherwise(fallback),
            _ => throw new InvalidOperationException($"{nameof(ListSegmentsForPricePointError)} holds no value.")
        };

    public void Match(Action<EventBasedBillingListSegmentsErrorsListSegmentsForPricePoint> onEventBasedBillingListSegmentsErrorsListSegmentsForPricePoint,
        Action<RawError> onNoContent,
        Action<RawError> otherwise)
    {
        if (TryGetEventBasedBillingListSegmentsErrorsListSegmentsForPricePoint(
            out var eventBasedBillingListSegmentsErrorsListSegmentsForPricePointValue)) onEventBasedBillingListSegmentsErrorsListSegmentsForPricePoint(
            eventBasedBillingListSegmentsErrorsListSegmentsForPricePointValue);
        else if (TryGetNoContent(out var noContentValue)) onNoContent(noContentValue);
        else if (TryGetRawError(out var fallback)) otherwise(fallback);
        else throw new InvalidOperationException($"{nameof(ListSegmentsForPricePointError)} holds no value.");
    }

    private static Task<ListSegmentsForPricePointError> Create(FailedResponse response) =>
        response.StatusCode switch
        {
            404 => response.RawBody().As(AsNoContent),
            422 => response.Json<EventBasedBillingListSegmentsErrorsListSegmentsForPricePoint>().As(
                AsEventBasedBillingListSegmentsErrorsListSegmentsForPricePoint),
            _ => response.RawBody().As(AsFallback)
        };

    internal static ApiErrorResponse<ListSegmentsForPricePointError> Response { get; } = new(Create);
}
