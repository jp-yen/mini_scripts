using System;
using System.Collections.Generic;

namespace FontSelector.Services.OpenType;

public class CmapTableParser
{
    private readonly BigEndianReader _reader;
    private readonly uint _offset;

    private readonly object _cmapLock = new();
    private List<(uint start, uint end)>? _cmapRanges;
    private bool _cmapParsed;
    private bool _hasFormat14Cmap;
    private int _subtableOffset12 = -1;
    private int _subtableOffset4 = -1;

    public CmapTableParser(BigEndianReader reader, uint offset)
    {
        _reader = reader;
        _offset = offset;
    }

    public bool HasFormat14Cmap
    {
        get
        {
            EnsureCmapParsed();
            return _hasFormat14Cmap;
        }
    }

    public IReadOnlyList<(uint start, uint end)>? CmapRanges
    {
        get
        {
            EnsureCmapParsed();
            return _cmapRanges;
        }
    }

    public bool HasGlyph(int codePoint)
    {
        EnsureCmapParsed();

        if (_cmapRanges is null || _cmapRanges.Count == 0)
            return false;

        return _cmapRanges.ContainsCodePoint((uint)codePoint);
    }

    private void EnsureCmapParsed()
    {
        if (!_cmapParsed)
        {
            lock (_cmapLock)
            {
                if (!_cmapParsed)
                {
                    ParseCmap();
                    _cmapParsed = true;
                }
            }
        }
    }

    private void ParseCmap()
    {
        int cmapOffset = (int)_offset;
        if (cmapOffset + 4 > _reader.Length) return;

        var numSubtables = _reader.ReadUInt16(cmapOffset + 2);
        int subtableOffset12 = -1;
        int subtable12Priority = -1;
        int subtableOffset4 = -1;
        int subtable4Priority = -1;

        for (int i = 0; i < numSubtables; i++)
        {
            int recOffset = cmapOffset + 4 + i * 8;
            if (recOffset + 8 > _reader.Length) break;

            var platformId = _reader.ReadUInt16(recOffset);
            var encodingId = _reader.ReadUInt16(recOffset + 2);
            var offset = (int)_reader.ReadUInt32(recOffset + 4);
            int absOffset = cmapOffset + offset;
            if (absOffset + 2 > _reader.Length) continue;

            var format = _reader.ReadUInt16(absOffset);
            if (format == 14)
            {
                _hasFormat14Cmap = true;
            }
            else if (format == 12)
            {
                int priority = (platformId, encodingId) switch
                {
                    (3, 10) => 3,
                    (0, _) => 2,
                    _ => 1
                };
                if (priority > subtable12Priority)
                {
                    subtable12Priority = priority;
                    subtableOffset12 = absOffset;
                }
            }
            else if (format == 4)
            {
                int priority = (platformId, encodingId) switch
                {
                    (3, 1) => 4,
                    (0, _) => 3,
                    (3, 0) => 2, // Windows Symbol
                    _ => 1
                };
                if (priority > subtable4Priority)
                {
                    subtable4Priority = priority;
                    subtableOffset4 = absOffset;
                }
            }
        }

        _subtableOffset12 = subtableOffset12;
        _subtableOffset4 = subtableOffset4;

        var rawRanges = new List<(uint start, uint end)>();

        // Format 12: 32 ビット全 Unicode (絵文字など)
        if (subtableOffset12 != -1 && subtableOffset12 + 16 <= _reader.Length)
        {
            var nGroups = _reader.ReadUInt32(subtableOffset12 + 12);
            int groupOffset = subtableOffset12 + 16;
            for (uint g = 0; g < nGroups; g++)
            {
                int currentOffset = groupOffset + (int)(g * 12);
                if (currentOffset + 8 > _reader.Length) break;

                var startChar = _reader.ReadUInt32(currentOffset);
                var endChar = _reader.ReadUInt32(currentOffset + 4);
                if (startChar <= endChar)
                {
                    rawRanges.Add((startChar, endChar));
                }
            }
        }

        // Format 4: 16 ビット BMP
        if (subtableOffset4 != -1 && subtableOffset4 + 14 <= _reader.Length)
        {
            var segCountX2 = _reader.ReadUInt16(subtableOffset4 + 6);
            int segCount = segCountX2 / 2;
            int endCodeOffset = subtableOffset4 + 14;
            int startCodeOffset = endCodeOffset + segCount * 2 + 2; // +2 for reservedPad

            if (startCodeOffset + segCount * 2 <= _reader.Length)
            {
                for (int s = 0; s < segCount; s++)
                {
                    var endCode = _reader.ReadUInt16(endCodeOffset + s * 2);
                    var startCode = _reader.ReadUInt16(startCodeOffset + s * 2);
                    if (startCode <= endCode && endCode != 0xFFFF)
                    {
                        rawRanges.Add((startCode, endCode));
                    }
                }
            }
        }

        if (rawRanges.Count == 0) return;

        // 区間をソートしてマージ
        rawRanges.Sort((a, b) => a.start.CompareTo(b.start));
        var merged = new List<(uint start, uint end)>(rawRanges.Count);
        var current = rawRanges[0];

        for (int i = 1; i < rawRanges.Count; i++)
        {
            var next = rawRanges[i];
            if (next.start <= current.end + 1)
            {
                current = (current.start, Math.Max(current.end, next.end));
            }
            else
            {
                merged.Add(current);
                current = next;
            }
        }
        merged.Add(current);

        _cmapRanges = merged;
    }

    /// <summary>
    /// 指定したコードポイントに対応するグリフ ID を取得します（未収録の場合は 0）。
    /// </summary>
    public ushort GetGlyphId(int codePoint)
    {
        EnsureCmapParsed();
        uint cp = (uint)codePoint;

        if (_subtableOffset12 != -1 && _subtableOffset12 + 16 <= _reader.Length)
        {
            var nGroups = _reader.ReadUInt32(_subtableOffset12 + 12);
            int groupOffset = _subtableOffset12 + 16;
            for (uint g = 0; g < nGroups; g++)
            {
                int currentOffset = groupOffset + (int)(g * 12);
                if (currentOffset + 12 > _reader.Length) break;

                var startChar = _reader.ReadUInt32(currentOffset);
                var endChar = _reader.ReadUInt32(currentOffset + 4);
                if (cp >= startChar && cp <= endChar)
                {
                    var startGlyphId = _reader.ReadUInt32(currentOffset + 8);
                    return (ushort)(startGlyphId + (cp - startChar));
                }
                if (cp < startChar) break;
            }
        }

        if (cp <= 0xFFFF && _subtableOffset4 != -1 && _subtableOffset4 + 14 <= _reader.Length)
        {
            var segCountX2 = _reader.ReadUInt16(_subtableOffset4 + 6);
            int segCount = segCountX2 / 2;
            int endCodeOffset = _subtableOffset4 + 14;
            int startCodeOffset = endCodeOffset + segCount * 2 + 2;
            int idDeltaOffset = startCodeOffset + segCount * 2;
            int idRangeOffsetBase = idDeltaOffset + segCount * 2;

            if (idRangeOffsetBase + segCount * 2 <= _reader.Length)
            {
                for (int s = 0; s < segCount; s++)
                {
                    var endCode = _reader.ReadUInt16(endCodeOffset + s * 2);
                    if (cp > endCode) continue;

                    var startCode = _reader.ReadUInt16(startCodeOffset + s * 2);
                    if (cp < startCode) break;

                    var idDelta = _reader.ReadInt16(idDeltaOffset + s * 2);
                    int rangeOffsetPos = idRangeOffsetBase + s * 2;
                    var idRangeOffset = _reader.ReadUInt16(rangeOffsetPos);

                    if (idRangeOffset == 0)
                    {
                        return (ushort)((cp + idDelta) & 0xFFFF);
                    }

                    int glyphIndexPos = rangeOffsetPos + idRangeOffset + (int)((cp - startCode) * 2);
                    if (glyphIndexPos + 2 <= _reader.Length)
                    {
                        var glyphId = _reader.ReadUInt16(glyphIndexPos);
                        return glyphId == 0 ? (ushort)0 : (ushort)((glyphId + idDelta) & 0xFFFF);
                    }
                    break;
                }
            }
        }

        return 0;
    }
}
