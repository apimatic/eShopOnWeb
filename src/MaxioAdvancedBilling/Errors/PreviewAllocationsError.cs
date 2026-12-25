using System;
using System.Diagnostics.CodeAnalysis;
using System.Threading.Tasks;
using MaxioAdvancedBilling.Core.ErrorResponse;
using MaxioAdvancedBilling.Core.Models;
using MaxioAdvancedBilling.Models;

namespace MaxioAdvancedBilling.Errors;

public sealed class PreviewAllocationsError : ApiError
{
    private readonly Optional<ComponentAllocationErrorPreviewAllocations> _componentAllocationErrorPreviewAllocationsValue;

    private PreviewAllocationsError(Optional<ComponentAllocationErrorPreviewAllocations> componentAllocationErrorPreviewAllocationsValue,
        Optional<RawError> fallback) : base(fallback)
    {
        _componentAllocationErrorPreviewAllocationsValue = componentAllocationErrorPreviewAllocationsValue;
    }

    private static PreviewAllocationsError AsComponentAllocationErrorPreviewAllocations(ComponentAllocationErrorPreviewAllocations value) =>
        new(Optional<ComponentAllocationErrorPreviewAllocations>.Some(value), default);

    private static PreviewAllocationsError AsFallback(RawError value) => new(default, Optional<RawError>.Some(value));

    public bool TryGetComponentAllocationErrorPreviewAllocations([NotNullWhen(true)] out ComponentAllocationErrorPreviewAllocations? value) =>
        _componentAllocationErrorPreviewAllocationsValue.TryGetValue(out value);

    public TResult Match<TResult>(Func<ComponentAllocationErrorPreviewAllocations, TResult> onComponentAllocationErrorPreviewAllocations,
        Func<RawError, TResult> otherwise) =>
        this switch
        {
            _ when TryGetComponentAllocationErrorPreviewAllocations(
                out var componentAllocationErrorPreviewAllocationsValue) => onComponentAllocationErrorPreviewAllocations(
                componentAllocationErrorPreviewAllocationsValue),
            _ when TryGetRawError(out var fallback) => otherwise(fallback),
            _ => throw new InvalidOperationException($"{nameof(PreviewAllocationsError)} holds no value.")
        };

    public void Match(Action<ComponentAllocationErrorPreviewAllocations> onComponentAllocationErrorPreviewAllocations,
        Action<RawError> otherwise)
    {
        if (TryGetComponentAllocationErrorPreviewAllocations(
            out var componentAllocationErrorPreviewAllocationsValue)) onComponentAllocationErrorPreviewAllocations(
            componentAllocationErrorPreviewAllocationsValue);
        else if (TryGetRawError(out var fallback)) otherwise(fallback);
        else throw new InvalidOperationException($"{nameof(PreviewAllocationsError)} holds no value.");
    }

    private static Task<PreviewAllocationsError> Create(FailedResponse response) =>
        response.StatusCode switch
        {
            422 => response.Json<ComponentAllocationErrorPreviewAllocations>().As(
                AsComponentAllocationErrorPreviewAllocations),
            _ => response.RawBody().As(AsFallback)
        };

    internal static ApiErrorResponse<PreviewAllocationsError> Response { get; } = new(Create);
}
