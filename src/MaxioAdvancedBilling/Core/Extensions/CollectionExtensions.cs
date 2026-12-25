using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Linq;

namespace MaxioAdvancedBilling.Core.Extensions;

internal static class CollectionExtensions
{
    extension<TSource>(IReadOnlyList<TSource> source)
    {
        public IReadOnlyList<TResult> Map<TResult>(Func<TSource, TResult> selector) =>
            [.. source.Select(selector)];
    }

    extension<TSource>(IReadOnlyDictionary<string, TSource> source)
    {
        public IReadOnlyDictionary<string, TResult> Map<TResult>(Func<TSource, TResult> selector) =>
            source.ToDictionary(kv => kv.Key, kv => selector(kv.Value));

        public IReadOnlyDictionary<string, TSource> ToOrdinalDictionary() =>
            source.ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal);
    }

#nullable disable annotations
    extension<TSource>(IReadOnlyDictionary<string, IReadOnlyDictionary<string, TSource>> source)
    {
        public IReadOnlyDictionary<string, IReadOnlyDictionary<string, TSource>> ToOrdinalDictionary() =>
            source.ToDictionary(pair => pair.Key, pair => OrdinalCopy(pair.Value), StringComparer.Ordinal);
    }

    extension<TSource>(IReadOnlyCollection<IReadOnlyDictionary<string, TSource>> source)
    {
        public IReadOnlyList<IReadOnlyDictionary<string, TSource>> ToOrdinalDictionaries() =>
            [.. source.Select(entries => OrdinalCopy(entries))];
    }
#nullable restore

    extension<TSource>(IReadOnlyList<IReadOnlyDictionary<string, TSource>> source)
    {
        public IReadOnlyList<IReadOnlyDictionary<string, TResult>> Map<TResult>(Func<TSource, TResult> selector) =>
            [.. source.Select(d => d.Map(selector))];
    }

    extension<TSource>(IReadOnlyDictionary<string, IReadOnlyList<TSource>> source)
    {
        public IReadOnlyDictionary<string, IReadOnlyList<TResult>> Map<TResult>(Func<TSource, TResult> selector) =>
            source.ToDictionary(kv => kv.Key, kv => kv.Value.Map(selector));
    }

    [return: NotNullIfNotNull(nameof(entries))]
    private static IReadOnlyDictionary<string, TSource>? OrdinalCopy<TSource>(IReadOnlyDictionary<string, TSource>? entries) =>
        entries?.ToOrdinalDictionary();
}
