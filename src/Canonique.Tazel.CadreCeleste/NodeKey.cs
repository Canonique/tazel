// SPDX-FileCopyrightText: 2026 Progmasoft <support@progmasoft.com>
// SPDX-FileCopyrightText: 2026 Canonique <contact@canonique.co>
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Threading;

namespace Canonique.Tazel.CadreCeleste;

/// <summary>Typed, immutable identity of a node in the Cadre Celeste evaluation graph.</summary>
public readonly record struct NodeKey(string Kind, string Name)
{
    /// <inheritdoc/>
    public override string ToString() => $"{Kind}:{Name}";
}

/// <summary>Implemented by evaluated node values that supply a deterministic content hash for change pruning.</summary>
public interface IContentHashable
{
    /// <summary>Deterministic 128-bit content hash of this value.</summary>
    ContentHash ContentHash { get; }
}

/// <summary>128-bit content digest used to detect value changes and prune downstream re-evaluation.</summary>
[System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Auto)]
public readonly record struct ContentHash(ulong High, ulong Low)
{
    /// <summary>Computes a deterministic 128-bit content hash from UTF-8 text.</summary>
    public static ContentHash FromString(string? text)
    {
        var bytes = text is null ? [] : Encoding.UTF8.GetBytes(text);
        return FromBytes(bytes);
    }

    /// <summary>Computes a deterministic 128-bit content hash from raw bytes.</summary>
    public static ContentHash FromBytes(ReadOnlySpan<byte> bytes)
    {
        Span<byte> digest = stackalloc byte[32];
        SHA256.HashData(bytes, digest);
        var high = BitConverter.ToUInt64(digest[..8]);
        var low = BitConverter.ToUInt64(digest[8..16]);
        return new ContentHash(high, low);
    }

    /// <summary>Computes a content hash for an arbitrary evaluated value.</summary>
    public static ContentHash FromValue(object? value) => value switch
    {
        null => new ContentHash(0, 0),
        ContentHash existing => existing,
        IContentHashable hashable => hashable.ContentHash,
        byte[] bytes => FromBytes(bytes),
        string text => FromString(text),
        IFormattable formattable => FromString($"{value.GetType().FullName}:{formattable.ToString(null, CultureInfo.InvariantCulture)}"),
        _ => FromString($"{value.GetType().FullName}:{value}"),
    };

    /// <inheritdoc/>
    public override string ToString() => $"{High:x16}{Low:x16}";
}

/// <summary>Exception thrown when a node directly or indirectly depends on itself.</summary>
[System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1032:Implement standard exception constructors", Justification = "A dependency cycle exception always requires the non-empty cycle chain.")]
public sealed class CycleException(IReadOnlyList<NodeKey> chain)
    : Exception($"dependency cycle detected: {string.Join(" -> ", chain)}")
{
    /// <summary>Ordered cycle chain starting and ending at the repeated node.</summary>
    public IReadOnlyList<NodeKey> Chain { get; } = chain;
}

/// <summary>Interns <see cref="NodeKey"/> instances into dense 32-bit integer identifiers.</summary>
internal sealed class KeyInterner
{
    private readonly Lock _gate = new();
    private readonly Dictionary<NodeKey, int> _toId = [];
    private readonly List<NodeKey> _toKey = [];

    public int Count
    {
        get
        {
            lock (_gate)
            {
                return _toKey.Count;
            }
        }
    }

    public int Intern(NodeKey key)
    {
        lock (_gate)
        {
            if (_toId.TryGetValue(key, out var existing))
            {
                return existing;
            }

            var id = _toKey.Count;
            _toKey.Add(key);
            _toId[key] = id;
            return id;
        }
    }

    public bool TryGetId(NodeKey key, out int id)
    {
        lock (_gate)
        {
            return _toId.TryGetValue(key, out id);
        }
    }

    public NodeKey GetKey(int id)
    {
        lock (_gate)
        {
            return _toKey[id];
        }
    }

    public Dictionary<int, int> Compact(IReadOnlySet<int> liveIds)
    {
        lock (_gate)
        {
            var remap = new Dictionary<int, int>(liveIds.Count);
            var nextToKey = new List<NodeKey>(liveIds.Count);
            var nextToId = new Dictionary<NodeKey, int>(liveIds.Count);
            for (var oldId = 0; oldId < _toKey.Count; oldId++)
            {
                if (!liveIds.Contains(oldId))
                {
                    continue;
                }

                var key = _toKey[oldId];
                var newId = nextToKey.Count;
                nextToKey.Add(key);
                nextToId[key] = newId;
                remap[oldId] = newId;
            }

            _toKey.Clear();
            _toKey.AddRange(nextToKey);
            _toId.Clear();
            foreach (var (key, id) in nextToId)
            {
                _toId[key] = id;
            }

            return remap;
        }
    }
}
