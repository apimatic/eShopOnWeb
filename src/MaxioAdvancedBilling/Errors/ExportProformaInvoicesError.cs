using System;
using System.Diagnostics.CodeAnalysis;
using System.Threading.Tasks;
using MaxioAdvancedBilling.Core.ErrorResponse;
using MaxioAdvancedBilling.Core.Models;
using MaxioAdvancedBilling.Models;

namespace MaxioAdvancedBilling.Errors;

public sealed class ExportProformaInvoicesError : ApiError
{
    private readonly Optional<RawError> _noContentValue;

    private readonly Optional<SingleErrorResponseModel> _singleErrorResponseModelValue;

    private ExportProformaInvoicesError(Optional<RawError> noContentValue,
        Optional<SingleErrorResponseModel> singleErrorResponseModelValue,
        Optional<RawError> fallback) : base(fallback)
    {
        _noContentValue = noContentValue;
        _singleErrorResponseModelValue = singleErrorResponseModelValue;
    }

    private static ExportProformaInvoicesError AsNoContent(RawError value) =>
        new(Optional<RawError>.Some(value), default, default);

    private static ExportProformaInvoicesError AsSingleErrorResponseModel(SingleErrorResponseModel value) =>
        new(default, Optional<SingleErrorResponseModel>.Some(value), default);

    private static ExportProformaInvoicesError AsFallback(RawError value) =>
        new(default, default, Optional<RawError>.Some(value));

    public bool TryGetNoContent([NotNullWhen(true)] out RawError? value) => _noContentValue.TryGetValue(out value);

    public bool TryGetSingleErrorResponseModel([NotNullWhen(true)] out SingleErrorResponseModel? value) =>
        _singleErrorResponseModelValue.TryGetValue(out value);

    public TResult Match<TResult>(Func<RawError, TResult> onNoContent,
        Func<SingleErrorResponseModel, TResult> onSingleErrorResponseModel,
        Func<RawError, TResult> otherwise) =>
        this switch
        {
            _ when TryGetNoContent(out var noContentValue) => onNoContent(noContentValue),
            _ when TryGetSingleErrorResponseModel(out var singleErrorResponseModelValue) => onSingleErrorResponseModel(
                singleErrorResponseModelValue),
            _ when TryGetRawError(out var fallback) => otherwise(fallback),
            _ => throw new InvalidOperationException($"{nameof(ExportProformaInvoicesError)} holds no value.")
        };

    public void Match(Action<RawError> onNoContent,
        Action<SingleErrorResponseModel> onSingleErrorResponseModel,
        Action<RawError> otherwise)
    {
        if (TryGetNoContent(out var noContentValue)) onNoContent(noContentValue);
        else if (TryGetSingleErrorResponseModel(out var singleErrorResponseModelValue)) onSingleErrorResponseModel(
            singleErrorResponseModelValue);
        else if (TryGetRawError(out var fallback)) otherwise(fallback);
        else throw new InvalidOperationException($"{nameof(ExportProformaInvoicesError)} holds no value.");
    }

    private static Task<ExportProformaInvoicesError> Create(FailedResponse response) =>
        response.StatusCode switch
        {
            404 => response.RawBody().As(AsNoContent),
            409 => response.Json<SingleErrorResponseModel>().As(AsSingleErrorResponseModel),
            _ => response.RawBody().As(AsFallback)
        };

    internal static ApiErrorResponse<ExportProformaInvoicesError> Response { get; } = new(Create);
}
