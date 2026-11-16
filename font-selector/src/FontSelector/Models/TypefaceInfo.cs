using System.Windows;
using System.Windows.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using FontSelector.Services;
using FontSelector.Services.OpenType;

namespace FontSelector.Models;

/// <summary>
/// Represents a single typeface (a specific weight/style/stretch variation within a font family).
/// Extended with metadata from GlyphTypeface and OpenType table analysis.
/// </summary>
public partial class TypefaceInfo : ObservableObject
{
    /// <summary>現在のフィルター条件に合致しているか（プルダウンで非合致書体をグレーアウト表示するために利用）</summary>
    [ObservableProperty] private bool _isFilterMatched = true;

    public string FamilyName { get; }
    public IReadOnlyList<string> AllFamilyNames { get; }
    public FontFamily FontFamily { get; }
    public FontWeight Weight { get; set; }
    public string WeightDisplay
    {
        get
        {
            var str = Weight.ToString();
            var val = Weight.ToOpenTypeWeight();
            // Weight.ToString() が既に数値（例: "250", "350"）の場合はそのまま数値を返し、
            // 名前（例: "Black", "Light", "Normal"）の場合は "Black (900)" のように数値を付加する
            return char.IsDigit(str[0]) ? str : $"{str} ({val})";
        }
    }
    public FontStyle Style { get; }
    public FontStretch Stretch { get; }
    public string DisplayName { get; set; }

    /// <summary>
    /// 軽量化された文字区間リスト（cmap から解析された文字範囲）。
    /// 同一フォントファイル間でインスタンスが共有され、メモリを最小限に抑えます。
    /// </summary>
    public IReadOnlyList<(uint start, uint end)>? CmapRanges { get; set; }

    /// <summary>
    /// フォントが指定された文字（32ビットUnicode絵文字含む）を収録しているか判定します。
    /// 二分探索（Binary Search）によりナノ秒単位・完全インメモリで高速判定します。
    /// </summary>
    public bool HasGlyph(int codePoint)
    {
        if (CmapRanges is not null && CmapRanges.Count > 0)
        {
            uint cp = (uint)codePoint;
            if (CmapRanges.ContainsCodePoint(cp))
                return true;

            // シンボルフォント / 私用領域エンコード (0xF020〜0xF0FF) の対応
            if (codePoint >= 0x20 && codePoint <= 0xFF)
            {
                uint symbolCp = 0xF000u | (uint)codePoint;
                if (CmapRanges.ContainsCodePoint(symbolCp))
                    return true;
            }

            return false;
        }

        // CmapRanges が直接取得できなかった場合のフォールバック（GlyphTypeface の CharacterToGlyphMap）
        try
        {
            var tf = new Typeface(FontFamily, Style, Weight, Stretch);
            if (tf.TryGetGlyphTypeface(out var glyphTypeface))
            {
                return glyphTypeface.CharacterToGlyphMap.ContainsKey(codePoint);
            }
        }
        catch
        {
        }

        return true;
    }

    /// <summary>
    /// 指定されたテキストのうち、この書体に収録されていない文字を豆腐（□）に置き換えます。
    /// </summary>
    public string FilterUnsupportedChars(string text)
    {
        if (string.IsNullOrEmpty(text)) return text;

        var sb = new System.Text.StringBuilder(text.Length);
        for (int i = 0; i < text.Length; i++)
        {
            int codePoint;
            int charCount = 1;
            if (char.IsSurrogatePair(text, i))
            {
                codePoint = char.ConvertToUtf32(text, i);
                charCount = 2;
            }
            else
            {
                codePoint = text[i];
            }

            if (codePoint == '\r' || codePoint == '\n' || codePoint == '\t' || codePoint == ' ')
            {
                sb.Append(text, i, charCount);
            }
            else if (HasGlyph(codePoint))
            {
                sb.Append(text, i, charCount);
            }
            else
            {
                sb.Append('□');
            }

            if (charCount == 2)
            {
                i++;
            }
        }

        return sb.ToString();
    }

    // ── Language / Spacing / Vendor ──
    [ObservableProperty] private IReadOnlyList<string> _languages = [];
    [ObservableProperty] private string _spacing = "不明";
    [ObservableProperty] private string _vendor = string.Empty;

    // ── Tier 1 ──
    /// <summary>File format: "TTF", "OTF", "TTC", or "不明"</summary>
    [ObservableProperty] private string _fileFormat = "不明";

    /// <summary>Install type: "システム", "ユーザー", or "不明"</summary>
    [ObservableProperty] private string _installType = "不明";

    // ── Tier 2 (OpenType Reader) ──
    [ObservableProperty] private bool _isVariableFont;
    [ObservableProperty] private IReadOnlyList<VariationAxis> _variationAxes = [];

    /// <summary>Category: "明朝 / セリフ", "ゴシック / サンセリフ", "等幅", etc.</summary>
    [ObservableProperty] private string _category = "不明";

    // ── Tier 3 ──
    [ObservableProperty] private bool _hasLigatures;
    [ObservableProperty] private bool _hasSlashedZero;
    [ObservableProperty] private bool _hasSmallCaps;
    [ObservableProperty] private bool _hasOldStyleNumerals;
    [ObservableProperty] private bool _hasStylisticSets;
    [ObservableProperty] private bool _hasNerdFonts;

    // ── Additional Fields ──
    [ObservableProperty] private bool _hasIvs;
    [ObservableProperty] private bool _hasEmoji;
    [ObservableProperty] private bool _hasJisLevel1;
    [ObservableProperty] private bool _hasJisLevel2;
    [ObservableProperty] private bool _hasJisLevel3And4;
    [ObservableProperty] private string _version = string.Empty;
    [ObservableProperty] private string _rawVersion = string.Empty;
    [ObservableProperty] private string _outlineFormat = "不明";

    /// <summary>Font file path (for reference)</summary>
    [ObservableProperty] private string _filePath = string.Empty;

    /// <summary>未インストールの一時読み込みフォントファイルか</summary>
    public bool IsLocalFile { get; init; }

    /// <summary>WebView2 の @font-face で参照する一意なエイリアス名</summary>
    public string? LocalFontAlias { get; init; }

    public TypefaceInfo(FontFamily fontFamily, string familyName, Typeface typeface)
    {
        FontFamily = fontFamily;
        FamilyName = familyName;
        AllFamilyNames = [.. fontFamily.FamilyNames.Values.Distinct()];
        Weight = typeface.Weight;
        Style = typeface.Style;
        Stretch = typeface.Stretch;
        DisplayName = BuildDisplayName(familyName, typeface.Stretch, typeface.Weight, typeface.Style);
    }

    public TypefaceInfo(FontFamily fontFamily, string familyName, IReadOnlyList<string> allFamilyNames, FontWeight weight, FontStyle style, FontStretch stretch)
    {
        FontFamily = fontFamily;
        FamilyName = familyName;
        AllFamilyNames = allFamilyNames.Count > 0 ? allFamilyNames : [familyName];
        Weight = weight;
        Style = style;
        Stretch = stretch;
        DisplayName = BuildDisplayName(familyName, stretch, weight, style);
    }

    public void UpdateWeight(FontWeight newWeight)
    {
        Weight = newWeight;
        DisplayName = BuildDisplayName(FamilyName, Stretch, Weight, Style);
    }

    private static string BuildDisplayName(string familyName, FontStretch stretch, FontWeight weight, FontStyle style)
        => $"{familyName} {BuildStyleName(stretch, weight, style)}";

    /// <summary>ファミリー名を除いた書体スタイル名（例: "Regular", "Bold", "Oblique", "Condensed Bold" 等）</summary>
    public string StyleName => BuildStyleName(Stretch, Weight, Style);

    public static string BuildStyleName(FontStretch stretch, FontWeight weight, FontStyle style)
    {
        var parts = new List<string>();

        if (stretch != FontStretches.Normal)
            parts.Add(stretch.ToString());

        if (weight != FontWeights.Normal && weight != FontWeights.Regular)
            parts.Add(weight.ToString());
        else if (style == FontStyles.Normal && stretch == FontStretches.Normal)
            parts.Add("Regular");

        if (style != FontStyles.Normal)
            parts.Add(style.ToString());

        return parts.Count > 0 ? string.Join(" ", parts) : "Regular";
    }

    public override string ToString() => StyleName;
}
