using System.Diagnostics;
using System.Text;
using System.Security.Cryptography;
using Lunil.Compiler;
using Lunil.Workspace;
using Lunil.Core.Text;

namespace Lunil.LanguageServer;

internal readonly record struct LspPosition(int Line, int Character);

internal readonly record struct LspRange(LspPosition Start, LspPosition End);

internal readonly record struct LspTextChange(LspRange? Range, string Text);

/// <summary>
/// A workspace text document stored as UTF-8 bytes. Disk-loaded documents keep only
/// the byte form; the UTF-16 view and the line index materialize lazily on first
/// use, so a large scanned workspace pays one byte copy per file instead of three
/// parallel representations. Lazy materialization races are benign: both racers
/// produce equal values and only the reference assignment races.
/// </summary>
internal sealed class LspTextDocument
{
    private string? _text;
    private string? _contentHash;
    private bool? _hasMetatableSyntax;

    internal bool HasMetatableSyntax => _hasMetatableSyntax ??=
        Utf8.Span.IndexOf("metatable"u8) >= 0 || Utf8.Span.IndexOf("__"u8) >= 0;


    internal void PrepareRevision()
    {
        _contentHash ??= Convert.ToHexStringLower(SHA256.HashData(Utf8.Span));
        _ = HasMetatableSyntax;
    }

    internal LuaWorkspaceDocument ToWorkspaceDocument(LuaModuleIdentity module)
    {
        PrepareRevision();

        return new LuaWorkspaceDocument(module, Uri.AbsoluteUri, ByteLength, _contentHash!,
            () => LuaSourceDocument.FromOwnedBytes(Utf8Array, Uri.AbsoluteUri));
    }

    private byte[]? _utf8;
    private LineMap? _lineStarts;
    private long _lastAccess;
    private int _recordedByteLength = -1;
    private bool _trimmed;

    public LspTextDocument(Uri uri, int version, string text, bool isOpen = true)
    {
        Uri = uri;
        Version = version;
        IsOpen = isOpen;
        _text = text;
    }

    /// <summary>Takes ownership of the decoded UTF-8 bytes (BOM, if present, is stripped).</summary>
    public LspTextDocument(Uri uri, int version, byte[] utf8, bool isOpen)
    {
        Uri = uri;
        Version = version;
        IsOpen = isOpen;
        // File.ReadAllBytes keeps a UTF-8 BOM that File.ReadAllText stripped; the
        // pipeline has no BOM handling of its own, so drop it to keep the byte view
        // identical to what the string-based path produced.
        _utf8 = utf8 is [0xEF, 0xBB, 0xBF, .. var rest] ? rest : utf8;
    }

    private LspTextDocument(
        Uri uri,
        int version,
        string? text,
        byte[]? utf8,
        LineMap? lineStarts,
        bool isOpen,
        int recordedByteLength,
        bool trimmed)
    {
        Uri = uri;
        Version = version;
        IsOpen = isOpen;
        _text = text;
        _utf8 = utf8;
        _lineStarts = lineStarts;
        _recordedByteLength = recordedByteLength;
        _trimmed = trimmed;
    }

    public Uri Uri { get; }

    public int Version { get; }

    public string Text
    {
        get
        {
            if (_text is null && _utf8 is null && Volatile.Read(ref _trimmed))
            {
                ReloadFromDisk();
                if (_text is null && _utf8 is null)
                {
                    // The disk copy vanished; watchers retire the document shortly.
                    return string.Empty;
                }
            }

            return _text ??= Encoding.UTF8.GetString(Utf8.Span);
        }
    }

    public bool IsOpen { get; }

    public bool IsTrimmed => Volatile.Read(ref _trimmed);

    public int ByteLength
    {
        get
        {
            if (_utf8 is not null)
            {
                return _utf8.Length;
            }

            if (_text is not null)
            {
                _recordedByteLength = Encoding.UTF8.GetByteCount(_text);
                return _recordedByteLength;
            }

            return Math.Max(0, _recordedByteLength);
        }
    }

    /// <summary>The UTF-8 encoding of the source; reused instead of re-encoding.</summary>
    public ReadOnlyMemory<byte> Utf8
    {
        get
        {
            if (_utf8 is null && _text is null && Volatile.Read(ref _trimmed))
            {
                ReloadFromDisk();
                if (_utf8 is null && _text is null)
                {
                    return ReadOnlyMemory<byte>.Empty;
                }
            }

            return _utf8 ??= Encoding.UTF8.GetBytes(Text);
        }
    }

    /// <summary>
    /// The canonical UTF-8 array backing <see cref="Utf8"/>. Analysis passes wrap this
    /// array without copying; callers must treat it as immutable.
    /// </summary>
    internal byte[] Utf8Array
    {
        get
        {
            if (_utf8 is null && _text is null && Volatile.Read(ref _trimmed))
            {
                ReloadFromDisk();
            }

            return _utf8 ??= Encoding.UTF8.GetBytes(Text);
        }
    }

    /// <summary>Marks the document as recently used for residency eviction ordering.</summary>
    internal void Touch() => Interlocked.Exchange(ref _lastAccess, Stopwatch.GetTimestamp());

    internal long LastAccess => Interlocked.Read(ref _lastAccess);

    /// <summary>
    /// Drops the materialized representations of a closed, disk-backed document so a
    /// huge scanned workspace does not keep every file resident; the first later use
    /// reloads from disk transparently. Non-file and open documents are ignored.
    /// </summary>
    public void Trim()
    {
        if (IsOpen || !Uri.IsFile)
        {
            return;
        }

        if (_text is not null)
        {
            _recordedByteLength = Encoding.UTF8.GetByteCount(_text);
        }

        Volatile.Write(ref _trimmed, true);
        _lineStarts = null;
        _text = null;
        if (_utf8 is not null)
        {
            _recordedByteLength = _utf8.Length;
            _utf8 = null;
        }
    }

    /// <summary>
    /// Restores a trimmed document from its file. Concurrent reloads are benign: both
    /// readers load identical bytes and the winning assignments stick.
    /// </summary>
    private void ReloadFromDisk()
    {
        try
        {
            if (!Uri.IsFile)
            {
                return;
            }

            var bytes = LanguageServerWorkspace.LoadDiskDocument(Uri, Version).Utf8Array;
            _utf8 = bytes;
            _contentHash = null;
            _hasMetatableSyntax = null;
            Volatile.Write(ref _trimmed, false);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
        }
    }

    public LspTextDocument WithOpen(bool isOpen)
    {
        if (IsOpen == isOpen)
        {
            return this;
        }

        return new LspTextDocument(Uri, Version, _text, _utf8, _lineStarts, isOpen, _recordedByteLength, _trimmed);
    }

    public LspTextDocument Apply(int version, IReadOnlyList<LspTextChange> changes)
    {
        var current = this;
        foreach (var change in changes)
        {
            if (change.Range is null)
            {
                current = new LspTextDocument(Uri, version, change.Text, IsOpen);
                continue;
            }

            var start = current.ToCharOffset(change.Range.Value.Start);
            var end = current.ToCharOffset(change.Range.Value.End);
            if (end < start)
            {
                throw new ArgumentException("Text change range end precedes its start.", nameof(changes));
            }

            var updated = string.Concat(current.Text.AsSpan(0, start), change.Text, current.Text.AsSpan(end));
            current = new LspTextDocument(Uri, version, updated, IsOpen);
        }

        return current.WithVersion(version);
    }

    public int ToByteOffset(LspPosition position)
    {
        var characterOffset = ToCharOffset(position);
        var lines = LineIndex;
        var line = Math.Clamp(position.Line, 0, lines.Characters.Length - 1);
        var start = lines.Characters[line];
        return lines.Bytes[line] + Encoding.UTF8.GetByteCount(Text.AsSpan(start, characterOffset - start));
    }

    public LspPosition ToPosition(int byteOffset)
    {
        var utf8 = Utf8.Span;
        var bounded = Math.Clamp(byteOffset, 0, utf8.Length);
        while (bounded > 0 && bounded < utf8.Length && (utf8[bounded] & 0xC0) == 0x80)
        {
            bounded--;
        }

        var lines = LineIndex;
        var found = Array.BinarySearch(lines.Bytes, bounded);
        var line = found >= 0 ? found : ~found - 1;
        var start = lines.Bytes[line];
        // The interior of CRLF is not an addressable editor position.
        if (bounded > start && bounded < utf8.Length && utf8[bounded - 1] == '\r' && utf8[bounded] == '\n')
        {
            bounded--;
        }

        return new LspPosition(line, Encoding.UTF8.GetCharCount(utf8[start..bounded]));
    }

    public LspRange ToRange(TextSpan span) => new(
        ToPosition(span.Start),
        ToPosition(span.End));

    public int ToCharOffset(LspPosition position)
    {
        var lineStarts = LineIndex.Characters;
        var line = Math.Clamp(position.Line, 0, lineStarts.Length - 1);
        var lineStart = lineStarts[line];
        var lineEnd = line + 1 < lineStarts.Length ? lineStarts[line + 1] : Text.Length;
        while (lineEnd > lineStart && Text[lineEnd - 1] is '\r' or '\n')
        {
            lineEnd--;
        }

        var result = lineStart + Math.Clamp(position.Character, 0, lineEnd - lineStart);
        if (result > lineStart && result < Text.Length &&
            char.IsHighSurrogate(Text[result - 1]) && char.IsLowSurrogate(Text[result]))
        {
            result--;
        }

        return result;
    }

    private LineMap LineIndex => _lineStarts ??= BuildLineStarts(Utf8.Span);

    internal LspTextDocument WithVersion(int version) => Version == version
        ? this
        : new LspTextDocument(Uri, version, _text, _utf8, _lineStarts, IsOpen, _recordedByteLength, _trimmed);

    // Index once in both encodings. Token-heavy requests convert thousands of ranges.
    private sealed record LineMap(int[] Bytes, int[] Characters);

    private static LineMap BuildLineStarts(ReadOnlySpan<byte> source)
    {
        var bytes = new List<int> { 0 };
        var characters = new List<int> { 0 };
        var start = 0;
        while (start < source.Length)
        {
            var length = source[start..].IndexOfAny((byte)'\n', (byte)'\r');
            if (length < 0)
            {
                break;
            }

            var end = start + length + 1;
            if (end < source.Length && source[end - 1] == '\r' && source[end] == '\n')
            {
                end++;
            }

            bytes.Add(end);
            characters.Add(characters[^1] + Encoding.UTF8.GetCharCount(source[start..end]));
            start = end;
        }

        return new LineMap([.. bytes], [.. characters]);
    }
}
