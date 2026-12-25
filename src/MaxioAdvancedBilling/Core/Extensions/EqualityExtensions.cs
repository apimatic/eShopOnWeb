using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Text.Json;
using MaxioAdvancedBilling.Core.Models;

namespace MaxioAdvancedBilling.Core.Extensions;

internal static class EqualityExtensions
{
    extension<T>(T? value) where T : IEquatable<T>?
    {
        public bool ValueEquals(T? other)
        {
#if NET
            if (value is ReadOnlyMemory<byte> bytes && other is ReadOnlyMemory<byte> otherBytes)
                return bytes.ValueEquals(otherBytes);
#endif
            return EqualityComparer<T?>.Default.Equals(value, other);
        }
    }

    extension<T>(T? value) where T : struct, IEquatable<T>
    {
        public bool ValueEquals(T? other) => EqualityComparer<T?>.Default.Equals(value, other);
    }

    extension(JsonElement element)
    {
        public bool ValueEquals(JsonElement other) =>
            element.ValueKind is JsonValueKind.Undefined || other.ValueKind is JsonValueKind.Undefined
                ? element.ValueKind == other.ValueKind
                : JsonElement.DeepEquals(element, other);
    }

    extension(JsonElement? element)
    {
        public bool ValueEquals(JsonElement? other) =>
            element is null ? other is null : other is not null && element.Value.ValueEquals(other.Value);
    }

    extension(ReadOnlyMemory<byte> bytes)
    {
        public bool ValueEquals(ReadOnlyMemory<byte> other) => bytes.Span.SequenceEqual(other.Span);
    }

    extension(ReadOnlyMemory<byte>? bytes)
    {
        public bool ValueEquals(ReadOnlyMemory<byte>? other) =>
            bytes is null ? other is null : other is not null && bytes.Value.ValueEquals(other.Value);
    }

    extension(BinaryContent? content)
    {
        public bool ValueEquals(BinaryContent? other) => ReferenceEquals(content, other);
    }

    extension<T>(IReadOnlyCollection<T?>? items) where T : IEquatable<T>?
    {
        public bool ValueEquals(IReadOnlyCollection<T?>? other) =>
            ItemsEqual(items, other, (item, otherItem) => item.ValueEquals(otherItem));
    }

    extension<T>(IReadOnlyCollection<T?>? items) where T : struct, IEquatable<T>
    {
        public bool ValueEquals(IReadOnlyCollection<T?>? other) =>
            ItemsEqual(items, other, (item, otherItem) => item.ValueEquals(otherItem));
    }

    extension(IReadOnlyCollection<JsonElement>? items)
    {
        public bool ValueEquals(IReadOnlyCollection<JsonElement>? other) =>
            ItemsEqual(items, other, (item, otherItem) => item.ValueEquals(otherItem));
    }

    extension(IReadOnlyCollection<JsonElement?>? items)
    {
        public bool ValueEquals(IReadOnlyCollection<JsonElement?>? other) =>
            ItemsEqual(items, other, (item, otherItem) => item.ValueEquals(otherItem));
    }

    extension(IReadOnlyCollection<ReadOnlyMemory<byte>>? items)
    {
        public bool ValueEquals(IReadOnlyCollection<ReadOnlyMemory<byte>>? other) =>
            ItemsEqual(items, other, (item, otherItem) => item.ValueEquals(otherItem));
    }

    extension(IReadOnlyCollection<ReadOnlyMemory<byte>?>? items)
    {
        public bool ValueEquals(IReadOnlyCollection<ReadOnlyMemory<byte>?>? other) =>
            ItemsEqual(items, other, (item, otherItem) => item.ValueEquals(otherItem));
    }

    extension(IReadOnlyCollection<BinaryContent?>? items)
    {
        public bool ValueEquals(IReadOnlyCollection<BinaryContent?>? other) =>
            ItemsEqual(items, other, (item, otherItem) => item.ValueEquals(otherItem));
    }

    extension<T>(IReadOnlyCollection<IReadOnlyCollection<T?>?>? items) where T : IEquatable<T>?
    {
        public bool ValueEquals(IReadOnlyCollection<IReadOnlyCollection<T?>?>? other) =>
            ItemsEqual(items, other, (item, otherItem) => item.ValueEquals(otherItem));
    }

    extension(IReadOnlyCollection<IReadOnlyCollection<JsonElement>?>? items)
    {
        public bool ValueEquals(IReadOnlyCollection<IReadOnlyCollection<JsonElement>?>? other) =>
            ItemsEqual(items, other, (item, otherItem) => item.ValueEquals(otherItem));
    }

    extension<T>(IReadOnlyCollection<IReadOnlyCollection<IReadOnlyCollection<T?>?>?>? items) where T : IEquatable<T>?
    {
        public bool ValueEquals(IReadOnlyCollection<IReadOnlyCollection<IReadOnlyCollection<T?>?>?>? other) =>
            ItemsEqual(items, other, (item, otherItem) => item.ValueEquals(otherItem));
    }

    extension<T>(IReadOnlyCollection<IReadOnlyCollection<IReadOnlyCollection<IReadOnlyCollection<T?>?>?>?>? items)
        where T : IEquatable<T>?
    {
        public bool ValueEquals(
            IReadOnlyCollection<IReadOnlyCollection<IReadOnlyCollection<IReadOnlyCollection<T?>?>?>?>? other) =>
            ItemsEqual(items, other, (item, otherItem) => item.ValueEquals(otherItem));
    }

    extension<TKey, TValue>(IReadOnlyCollection<IReadOnlyDictionary<TKey, TValue>?>? items)
        where TValue : IEquatable<TValue>?
    {
        public bool ValueEquals(IReadOnlyCollection<IReadOnlyDictionary<TKey, TValue>?>? other) =>
            ItemsEqual(items, other, (item, otherItem) => item.ValueEquals(otherItem));
    }

    extension<TKey>(IReadOnlyCollection<IReadOnlyDictionary<TKey, JsonElement>?>? items)
    {
        public bool ValueEquals(IReadOnlyCollection<IReadOnlyDictionary<TKey, JsonElement>?>? other) =>
            ItemsEqual(items, other, (item, otherItem) => item.ValueEquals(otherItem));
    }

    extension<TKey, TValue>(IReadOnlyDictionary<TKey, TValue>? entries) where TValue : IEquatable<TValue>?
    {
        public bool ValueEquals(IReadOnlyDictionary<TKey, TValue>? other) =>
            EntriesEqual(entries, other, (value, otherValue) => value.ValueEquals(otherValue));
    }

    extension<TKey, TValue>(IReadOnlyDictionary<TKey, TValue?>? entries) where TValue : struct, IEquatable<TValue>
    {
        public bool ValueEquals(IReadOnlyDictionary<TKey, TValue?>? other) =>
            EntriesEqual(entries, other, (value, otherValue) => value.ValueEquals(otherValue));
    }

    extension<TKey>(IReadOnlyDictionary<TKey, JsonElement>? entries)
    {
        public bool ValueEquals(IReadOnlyDictionary<TKey, JsonElement>? other) =>
            EntriesEqual(entries, other, (value, otherValue) => value.ValueEquals(otherValue));
    }

    extension<TKey>(IReadOnlyDictionary<TKey, JsonElement?>? entries)
    {
        public bool ValueEquals(IReadOnlyDictionary<TKey, JsonElement?>? other) =>
            EntriesEqual(entries, other, (value, otherValue) => value.ValueEquals(otherValue));
    }

    extension<TKey>(IReadOnlyDictionary<TKey, ReadOnlyMemory<byte>>? entries)
    {
        public bool ValueEquals(IReadOnlyDictionary<TKey, ReadOnlyMemory<byte>>? other) =>
            EntriesEqual(entries, other, (value, otherValue) => value.ValueEquals(otherValue));
    }

    extension<TKey>(IReadOnlyDictionary<TKey, ReadOnlyMemory<byte>?>? entries)
    {
        public bool ValueEquals(IReadOnlyDictionary<TKey, ReadOnlyMemory<byte>?>? other) =>
            EntriesEqual(entries, other, (value, otherValue) => value.ValueEquals(otherValue));
    }

#nullable disable annotations
    extension<TKey>(IReadOnlyDictionary<TKey, BinaryContent> entries)
    {
        public bool ValueEquals(IReadOnlyDictionary<TKey, BinaryContent> other) =>
            EntriesEqual(entries, other, (value, otherValue) => value.ValueEquals(otherValue));
    }

    extension<TKey, T>(IReadOnlyDictionary<TKey, IReadOnlyList<T>> entries) where T : IEquatable<T>
    {
        public bool ValueEquals(IReadOnlyDictionary<TKey, IReadOnlyList<T>> other) =>
            EntriesEqual(entries, other, (value, otherValue) => value.ValueEquals(otherValue));
    }

    extension<TKey>(IReadOnlyDictionary<TKey, IReadOnlyList<JsonElement>> entries)
    {
        public bool ValueEquals(IReadOnlyDictionary<TKey, IReadOnlyList<JsonElement>> other) =>
            EntriesEqual(entries, other, (value, otherValue) => value.ValueEquals(otherValue));
    }

    extension<TKey, TInnerKey, TValue>(IReadOnlyDictionary<TKey, IReadOnlyDictionary<TInnerKey, TValue>> entries)
        where TValue : IEquatable<TValue>
    {
        public bool ValueEquals(IReadOnlyDictionary<TKey, IReadOnlyDictionary<TInnerKey, TValue>> other) =>
            EntriesEqual(entries, other, (value, otherValue) => value.ValueEquals(otherValue));
    }

    extension<TKey, TInnerKey>(IReadOnlyDictionary<TKey, IReadOnlyDictionary<TInnerKey, JsonElement>> entries)
    {
        public bool ValueEquals(IReadOnlyDictionary<TKey, IReadOnlyDictionary<TInnerKey, JsonElement>> other) =>
            EntriesEqual(entries, other, (value, otherValue) => value.ValueEquals(otherValue));
    }

    extension<TKey>(IReadOnlyDictionary<TKey, Uri> entries)
    {
        public bool ValueEquals(IReadOnlyDictionary<TKey, Uri> other) =>
            EntriesEqual(entries, other, (value, otherValue) => value.ValueEquals(otherValue));
    }

    extension<TKey>(IReadOnlyCollection<IReadOnlyDictionary<TKey, Uri>> items)
    {
        public bool ValueEquals(IReadOnlyCollection<IReadOnlyDictionary<TKey, Uri>> other) =>
            ItemsEqual(items, other, (item, otherItem) => item.ValueEquals(otherItem));
    }

    extension<TKey>(IReadOnlyDictionary<TKey, IReadOnlyList<Uri>> entries)
    {
        public bool ValueEquals(IReadOnlyDictionary<TKey, IReadOnlyList<Uri>> other) =>
            EntriesEqual(entries, other, (value, otherValue) => value.ValueEquals(otherValue));
    }

    extension<TKey, TInnerKey>(IReadOnlyDictionary<TKey, IReadOnlyDictionary<TInnerKey, Uri>> entries)
    {
        public bool ValueEquals(IReadOnlyDictionary<TKey, IReadOnlyDictionary<TInnerKey, Uri>> other) =>
            EntriesEqual(entries, other, (value, otherValue) => value.ValueEquals(otherValue));
    }
#nullable restore

    extension(object? value)
    {
        public bool ValueEquals(object? other) =>
            (value, other) switch
            {
                (null, null) => true,
                (null, _) or (_, null) => false,
                (JsonElement element, JsonElement otherElement) => element.ValueEquals(otherElement),
                (ReadOnlyMemory<byte> bytes, ReadOnlyMemory<byte> otherBytes) => bytes.ValueEquals(otherBytes),
                (string text, string otherText) => text.ValueEquals(otherText),
                _ when TryReadEntries(value, out var entries) && TryReadEntries(other, out var otherEntries) =>
                    EntriesEqual(entries, otherEntries, (item, otherItem) => item.ValueEquals(otherItem)),
                (IEnumerable items, IEnumerable otherItems) =>
                    ItemsEqual<object?>(
                        [.. items.Cast<object?>()],
                        [.. otherItems.Cast<object?>()],
                        (item, otherItem) => item.ValueEquals(otherItem)),
                ({ } left, { } right) => left.Equals(right),
            };
    }

    extension(ref HashCode hash)
    {
        public void AddValue<T>(T? value) where T : IEquatable<T>?
        {
#if NET
            if (value is ReadOnlyMemory<byte> bytes)
            {
                hash.AddValue(bytes);
                return;
            }
#endif
            hash.Add(value);
        }

        public void AddValue<T>(T? value) where T : struct, IEquatable<T> => hash.Add(value);

        public void AddValue(JsonElement element) => hash.Add(element.GetDeepHashCode());

        public void AddValue(JsonElement? element) => hash.Add(element?.GetDeepHashCode());

        public void AddValue(ReadOnlyMemory<byte> bytes)
        {
            foreach (var item in bytes.Span)
                hash.Add(item);
        }

        public void AddValue(ReadOnlyMemory<byte>? bytes) =>
            hash.AddValue(bytes ?? ReadOnlyMemory<byte>.Empty);

        public void AddValue(BinaryContent? content) => hash.Add(content);

        public void AddValue<T>(IReadOnlyCollection<T?>? items) where T : IEquatable<T>?
        {
            foreach (var item in items ?? [])
                hash.AddValue(item);
        }

        public void AddValue<T>(IReadOnlyCollection<T?>? items) where T : struct, IEquatable<T>
        {
            foreach (var item in items ?? [])
                hash.AddValue(item);
        }

        public void AddValue(IReadOnlyCollection<JsonElement>? items)
        {
            foreach (var item in items ?? [])
                hash.AddValue(item);
        }

        public void AddValue(IReadOnlyCollection<JsonElement?>? items)
        {
            foreach (var item in items ?? [])
                hash.AddValue(item);
        }

        public void AddValue(IReadOnlyCollection<ReadOnlyMemory<byte>>? items)
        {
            foreach (var item in items ?? [])
                hash.AddValue(item);
        }

        public void AddValue(IReadOnlyCollection<ReadOnlyMemory<byte>?>? items)
        {
            foreach (var item in items ?? [])
                hash.AddValue(item);
        }

        public void AddValue(IReadOnlyCollection<BinaryContent?>? items)
        {
            foreach (var item in items ?? [])
                hash.AddValue(item);
        }

        public void AddValue<T>(IReadOnlyCollection<IReadOnlyCollection<T?>?>? items) where T : IEquatable<T>?
        {
            foreach (var item in items ?? [])
                hash.AddValue(item);
        }

        public void AddValue(IReadOnlyCollection<IReadOnlyCollection<JsonElement>?>? items)
        {
            foreach (var item in items ?? [])
                hash.AddValue(item);
        }

        public void AddValue<T>(IReadOnlyCollection<IReadOnlyCollection<IReadOnlyCollection<T?>?>?>? items)
            where T : IEquatable<T>?
        {
            foreach (var item in items ?? [])
                hash.AddValue(item);
        }

        public void AddValue<T>(
            IReadOnlyCollection<IReadOnlyCollection<IReadOnlyCollection<IReadOnlyCollection<T?>?>?>?>? items)
            where T : IEquatable<T>?
        {
            foreach (var item in items ?? [])
                hash.AddValue(item);
        }

        public void AddValue<TKey, TValue>(IReadOnlyCollection<IReadOnlyDictionary<TKey, TValue>?>? items)
            where TValue : IEquatable<TValue>?
        {
            foreach (var item in items ?? [])
                hash.AddValue(item);
        }

        public void AddValue<TKey>(IReadOnlyCollection<IReadOnlyDictionary<TKey, JsonElement>?>? items)
        {
            foreach (var item in items ?? [])
                hash.AddValue(item);
        }

        public void AddValue<TKey, TValue>(IReadOnlyDictionary<TKey, TValue>? entries)
            where TValue : IEquatable<TValue>? =>
            hash.Add(EntriesHash(entries, (ref entry, value) => entry.AddValue(value)));

        public void AddValue<TKey, TValue>(IReadOnlyDictionary<TKey, TValue?>? entries)
            where TValue : struct, IEquatable<TValue> =>
            hash.Add(EntriesHash(entries, (ref entry, value) => entry.AddValue(value)));

        public void AddValue<TKey>(IReadOnlyDictionary<TKey, JsonElement>? entries) =>
            hash.Add(EntriesHash(entries, (ref entry, value) => entry.AddValue(value)));

        public void AddValue<TKey>(IReadOnlyDictionary<TKey, JsonElement?>? entries) =>
            hash.Add(EntriesHash(entries, (ref entry, value) => entry.AddValue(value)));

        public void AddValue<TKey>(IReadOnlyDictionary<TKey, ReadOnlyMemory<byte>>? entries) =>
            hash.Add(EntriesHash(entries, (ref entry, value) => entry.AddValue(value)));

        public void AddValue<TKey>(IReadOnlyDictionary<TKey, ReadOnlyMemory<byte>?>? entries) =>
            hash.Add(EntriesHash(entries, (ref entry, value) => entry.AddValue(value)));

#nullable disable annotations
        public void AddValue<TKey>(IReadOnlyDictionary<TKey, BinaryContent> entries) =>
            hash.Add(EntriesHash(entries, (ref entry, value) => entry.AddValue(value)));

        public void AddValue<TKey, T>(IReadOnlyDictionary<TKey, IReadOnlyList<T>> entries)
            where T : IEquatable<T> =>
            hash.Add(EntriesHash(entries, (ref entry, value) => entry.AddValue(value)));

        public void AddValue<TKey>(IReadOnlyDictionary<TKey, IReadOnlyList<JsonElement>> entries) =>
            hash.Add(EntriesHash(entries, (ref entry, value) => entry.AddValue(value)));

        public void AddValue<TKey, TInnerKey, TValue>(
            IReadOnlyDictionary<TKey, IReadOnlyDictionary<TInnerKey, TValue>> entries)
            where TValue : IEquatable<TValue> =>
            hash.Add(EntriesHash(entries, (ref entry, value) => entry.AddValue(value)));

        public void AddValue<TKey, TInnerKey>(
            IReadOnlyDictionary<TKey, IReadOnlyDictionary<TInnerKey, JsonElement>> entries) =>
            hash.Add(EntriesHash(entries, (ref entry, value) => entry.AddValue(value)));

        public void AddValue<TKey>(IReadOnlyDictionary<TKey, Uri> entries) =>
            hash.Add(EntriesHash(entries, (ref entry, value) => entry.AddValue(value)));

        public void AddValue<TKey>(IReadOnlyCollection<IReadOnlyDictionary<TKey, Uri>> items)
        {
            foreach (var item in items ?? [])
                hash.AddValue(item);
        }

        public void AddValue<TKey>(IReadOnlyDictionary<TKey, IReadOnlyList<Uri>> entries) =>
            hash.Add(EntriesHash(entries, (ref entry, value) => entry.AddValue(value)));

        public void AddValue<TKey, TInnerKey>(
            IReadOnlyDictionary<TKey, IReadOnlyDictionary<TInnerKey, Uri>> entries) =>
            hash.Add(EntriesHash(entries, (ref entry, value) => entry.AddValue(value)));
#nullable restore

        public void AddValue(object? value)
        {
            switch (value)
            {
                case JsonElement element:
                    hash.AddValue(element);
                    break;
                case ReadOnlyMemory<byte> bytes:
                    hash.AddValue(bytes);
                    break;
                case string text:
                    hash.AddValue(text);
                    break;
                case not null when TryReadEntries(value, out var entries):
                    hash.Add(EntriesHash(entries, (ref entry, item) => entry.AddValue(item)));
                    break;
                case IEnumerable items:
                    foreach (var item in items)
                        hash.AddValue(item);
                    break;
                default:
                    hash.Add(value);
                    break;
            }
        }
    }

    private delegate void AddEntryValue<in TValue>(ref HashCode entry, TValue value);

    private static bool TryReadEntries(
        object? value,
        [NotNullWhen(true)] out IReadOnlyDictionary<object, object?>? entries)
    {
        entries = value switch
        {
            IDictionary dictionary =>
                dictionary.Keys.Cast<object>().ToDictionary<object, object, object?>(key => key, key => dictionary[key]),
            IEnumerable when value.GetType().GetInterfaces().FirstOrDefault(type =>
                    type.IsGenericType && type.GetGenericTypeDefinition() == typeof(IReadOnlyDictionary<,>)) is { } map
                && map.GetProperty(nameof(IReadOnlyDictionary<,>.Keys))?.GetValue(value) is IEnumerable keys
                && map.GetProperty("Item") is { } entry =>
                keys.Cast<object>().ToDictionary<object, object, object?>(key => key, key => entry.GetValue(value, [key])),
            _ => null,
        };

        return entries is not null;
    }

    private static bool ItemsEqual<T>(
        IReadOnlyCollection<T>? items,
        IReadOnlyCollection<T>? other,
        Func<T, T, bool> itemEquals)
    {
        if (ReferenceEquals(items, other))
            return true;

        if (items is null || other is null || items.Count != other.Count)
            return false;

        using var otherItems = other.GetEnumerator();
        foreach (var item in items)
        {
            if (!otherItems.MoveNext() || !itemEquals(item, otherItems.Current))
                return false;
        }

        return true;
    }

    private static bool EntriesEqual<TKey, TValue>(
        IReadOnlyDictionary<TKey, TValue>? entries,
        IReadOnlyDictionary<TKey, TValue>? other,
        Func<TValue, TValue, bool> valueEquals)
    {
        if (ReferenceEquals(entries, other))
            return true;

        if (entries is null || other is null || entries.Count != other.Count)
            return false;

        foreach (var pair in entries)
        {
            if (!other.TryGetValue(pair.Key, out var value) || !valueEquals(pair.Value, value))
                return false;
        }

        return true;
    }

    private static int? EntriesHash<TKey, TValue>(
        IReadOnlyDictionary<TKey, TValue>? entries,
        AddEntryValue<TValue> addValue)
    {
        if (entries is null)
            return null;

        var sum = 0;
        foreach (var pair in entries)
        {
            var entry = new HashCode();
            entry.Add(pair.Key);
            addValue(ref entry, pair.Value);
            sum = unchecked(sum + entry.ToHashCode());
        }

        return sum;
    }
}
