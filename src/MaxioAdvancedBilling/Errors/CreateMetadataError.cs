using System;
using System.Diagnostics.CodeAnalysis;
using System.Threading.Tasks;
using MaxioAdvancedBilling.Core.ErrorResponse;
using MaxioAdvancedBilling.Core.Models;
using MaxioAdvancedBilling.Models;

namespace MaxioAdvancedBilling.Errors;

public sealed class CreateMetadataError : ApiError
{
    private readonly Optional<SingleErrorResponseModel> _singleErrorResponseModelValue;

    private CreateMetadataError(Optional<SingleErrorResponseModel> singleErrorResponseModelValue,
        Optional<RawError> fallback) : base(fallback)
    {
        _singleErrorResponseModelValue = singleErrorResponseModelValue;
    }

    private static CreateMetadataError AsSingleErrorResponseModel(SingleErrorResponseModel value) =>
        new(Optional<SingleErrorResponseModel>.Some(value), default);

    private static CreateMetadataError AsFallback(RawError value) => new(default, Optional<RawError>.Some(value));

    public bool TryGetSingleErrorResponseModel([NotNullWhen(true)] out SingleErrorResponseModel? value) =>
        _singleErrorResponseModelValue.TryGetValue(out value);

    public TResult Match<TResult>(Func<SingleErrorResponseModel, TResult> onSingleErrorResponseModel,
        Func<RawError, TResult> otherwise) =>
        this switch
        {
            _ when TryGetSingleErrorResponseModel(out var singleErrorResponseModelValue) => onSingleErrorResponseModel(
                singleErrorResponseModelValue),
            _ when TryGetRawError(out var fallback) => otherwise(fallback),
            _ => throw new InvalidOperationException($"{nameof(CreateMetadataError)} holds no value.")
        };

    public void Match(Action<SingleErrorResponseModel> onSingleErrorResponseModel, Action<RawError> otherwise)
    {
        if (TryGetSingleErrorResponseModel(out var singleErrorResponseModelValue)) onSingleErrorResponseModel(
            singleErrorResponseModelValue);
        else if (TryGetRawError(out var fallback)) otherwise(fallback);
        else throw new InvalidOperationException($"{nameof(CreateMetadataError)} holds no value.");
    }

    private static Task<CreateMetadataError> Create(FailedResponse response) =>
        response.StatusCode switch
        {
            422 => response.Json<SingleErrorResponseModel>().As(AsSingleErrorResponseModel),
            _ => response.RawBody().As(AsFallback)
        };

    internal static ApiErrorResponse<CreateMetadataError> Response { get; } = new(Create);
}
