// SPDX-FileCopyrightText: 2027 Canonique <contact@canonique.co>
// SPDX-License-Identifier: MIT

using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;

namespace Canonique.Tazel.Dsl.Module.Prelude;

/// <summary>
/// The keys that a reader of a remote cache takes: one, or several while a new one takes the place of the last, as
/// <c>["ed25519:…", "ed25519:…"]</c>. A key that is null or empty, as from an environment variable that is not set, is left out.
/// </summary>
[CollectionBuilder(typeof(KeyList), nameof(Create))]
public sealed class KeyList : IEnumerable<string?>
{
    private readonly string[] _items;

    // Named as the property, by which the host of plugins makes it again.
    private KeyList(string[] items) => _items = items;

    /// <summary>The keys, in their order.</summary>
    public IReadOnlyList<string> Items => _items;

    /// <summary>One key, or none when it is null or empty.</summary>
    public static implicit operator KeyList(string? key) => FromKey(key);

    /// <summary>One key, or none when it is null or empty.</summary>
    public static KeyList FromKey(string? key) => Create([key]);

    /// <summary>Builds the keys of a collection expression.</summary>
    public static KeyList Create(ReadOnlySpan<string?> keys) => new([.. keys.ToArray().OfType<string>().Where(key => key.Length > 0)]);

    /// <inheritdoc/>
    // A list may be written with keys that are null, so its elements are; Items has none.
    public IEnumerator<string?> GetEnumerator() => ((IEnumerable<string?>)_items).GetEnumerator();

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
}
