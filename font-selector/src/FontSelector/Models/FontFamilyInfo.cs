using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Media;

namespace FontSelector.Models;

/// <summary>
/// Represents a font family with its associated typefaces (weight/style/stretch variations).
/// Extended with family-level aggregated metadata for listing, filtering, and previewing.
/// </summary>
public class FontFamilyInfo
{
    public string FamilyName { get; }
    public string Source { get; }
    public IReadOnlyList<TypefaceInfo> Typefaces { get; }

    private TypefaceInfo? _defaultTypeface;
    private IReadOnlyList<string>? _languages;
    private string? _samplePreviewText;

    public FontFamilyInfo(string familyName, IReadOnlyList<TypefaceInfo> typefaces, string source = "")
    {
        FamilyName = familyName;
        Source = string.IsNullOrEmpty(source) ? familyName : source;
        Typefaces = [.. typefaces
            .OrderBy(t => t.Weight.ToOpenTypeWeight())
            .ThenBy(t => GetStyleRank(t.Style))
            .ThenBy(t => Math.Abs(t.Stretch.ToOpenTypeStretch() - 5))
            .ThenBy(t => t.Stretch.ToOpenTypeStretch())
            .ThenBy(t => t.StyleName, StringComparer.OrdinalIgnoreCase)];
    }

    public static int GetStyleRank(FontStyle style)
    {
        if (style == FontStyles.Normal) return 0;
        if (style == FontStyles.Italic) return 1;
        if (style == FontStyles.Oblique) return 2;
        return 3;
    }

    /// <summary>ファミリー内の代表書体（Regular / Normal 400 を優先）</summary>
    public TypefaceInfo DefaultTypeface => _defaultTypeface ??= FindDefaultTypeface();

    /// <summary>所属書体数の表示（例: "18 書体"）</summary>
    public string TypefaceCountDisplay => $"{Typefaces.Count} 書体";

    /// <summary>一覧用のサンプル文字列（代表書体に未収録の文字は □ で表示）</summary>
    public string SamplePreviewText => _samplePreviewText ??= DefaultTypeface.FilterUnsupportedChars("AaBbCc あいう");

    /// <summary>日本語名・英語名を含む別名コレクション（検索用）</summary>
    public IReadOnlyList<string> AllFamilyNames =>
        Typefaces.Count > 0 ? Typefaces[0].AllFamilyNames : [FamilyName];

    // ── 集約メタデータ ──
    public string Category => DefaultTypeface.Category;
    public IReadOnlyList<string> Languages => _languages ??= [.. Typefaces.SelectMany(typeface => typeface.Languages).Distinct()];
    public string Spacing => DefaultTypeface.Spacing;
    public string Vendor => DefaultTypeface.Vendor;
    public string InstallType => DefaultTypeface.InstallType;
    public string FileFormat => DefaultTypeface.FileFormat;
    public string OutlineFormat => DefaultTypeface.OutlineFormat;
    public string FilePath => DefaultTypeface.FilePath;

    // ── 機能フラグ（いずれかの書体が対応していれば true） ──
    public bool IsVariableFont => Typefaces.Any(typeface => typeface.IsVariableFont);
    public bool HasNerdFonts => Typefaces.Any(typeface => typeface.HasNerdFonts);
    public bool HasLigatures => Typefaces.Any(typeface => typeface.HasLigatures);
    public bool HasSlashedZero => Typefaces.Any(typeface => typeface.HasSlashedZero);
    public bool HasIvs => Typefaces.Any(typeface => typeface.HasIvs);
    public bool HasEmoji => Typefaces.Any(typeface => typeface.HasEmoji);
    public bool HasJisLevel1 => Typefaces.Any(typeface => typeface.HasJisLevel1);
    public bool HasJisLevel2 => Typefaces.Any(typeface => typeface.HasJisLevel2);
    public bool HasJisLevel3And4 => Typefaces.Any(typeface => typeface.HasJisLevel3And4);

    /// <summary>
    /// フィルター条件に最も適合する書体をファミリー内から検索して返します。
    /// 各条件で候補が 0 件になる場合はその条件をスキップし、条件指定がない場合は DefaultTypeface を返します。
    /// </summary>
    public TypefaceInfo FindBestMatchingTypeface(FontFilterCriteria? criteria)
    {
        if (criteria is null || Typefaces.Count == 0) return DefaultTypeface;

        IReadOnlyList<TypefaceInfo> candidates = Typefaces;
        foreach (var predicate in criteria.GetTypefacePreferencePredicates())
        {
            var matched = candidates.Where(predicate).ToList();
            if (matched.Count > 0) candidates = matched;
        }

        return PickPreferredTypeface(candidates) ?? DefaultTypeface;
    }

    private TypefaceInfo FindDefaultTypeface()
    {
        if (Typefaces.Count == 0)
            return new TypefaceInfo(new FontFamily(Source), FamilyName, new Typeface(FamilyName));

        return PickPreferredTypeface(Typefaces) ?? Typefaces[0];
    }

    /// <summary>
    /// 候補から代表書体を選びます。
    /// 優先度: Regular(400)+Normal+標準幅 → Normal+標準幅 → 標準幅 → Normal → 先頭
    /// </summary>
    private static TypefaceInfo? PickPreferredTypeface(IReadOnlyList<TypefaceInfo> candidates)
    {
        static bool IsRegularWeight(TypefaceInfo t) => t.Weight == FontWeights.Normal || t.Weight == FontWeights.Regular;
        static bool IsNormalStyle(TypefaceInfo t) => t.Style == FontStyles.Normal;
        static bool IsNormalStretch(TypefaceInfo t) => t.Stretch == FontStretches.Normal;

        return candidates.FirstOrDefault(t => IsRegularWeight(t) && IsNormalStyle(t) && IsNormalStretch(t))
            ?? candidates.FirstOrDefault(t => IsNormalStyle(t) && IsNormalStretch(t))
            ?? candidates.FirstOrDefault(IsNormalStretch)
            ?? candidates.FirstOrDefault(IsNormalStyle)
            ?? candidates.FirstOrDefault();
    }

    public override string ToString() => FamilyName;
}
