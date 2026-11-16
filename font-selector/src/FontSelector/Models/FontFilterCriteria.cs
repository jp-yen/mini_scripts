using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace FontSelector.Models;

public enum FontFilterType
{
    None,
    Weight,
    Style,
    Stretch,
    Language,
    Spacing,
    Vendor,
    Category,
    FileFormat,
    OutlineFormat,
    InstallType,
    CharSet
}

public class FontFilterCriteria
{
    public string SearchText { get; set; } = string.Empty;
    public string SelectedWeight { get; set; } = FontLabels.All;
    public string SelectedStyle { get; set; } = FontLabels.All;
    public string SelectedStretch { get; set; } = FontLabels.All;
    public string SelectedLanguage { get; set; } = FontLabels.All;
    public string SelectedSpacing { get; set; } = FontLabels.All;
    public string SelectedVendor { get; set; } = FontLabels.All;
    public string SelectedCategory { get; set; } = FontLabels.All;
    public string SelectedFileFormat { get; set; } = FontLabels.All;
    public string SelectedOutlineFormat { get; set; } = FontLabels.All;
    public string SelectedInstallType { get; set; } = FontLabels.All;
    public string SelectedCharSet { get; set; } = FontLabels.All;
    public bool FilterNerdFonts { get; set; }
    public bool FilterLigatures { get; set; }
    public bool FilterSlashedZero { get; set; }
    public bool FilterVariableFont { get; set; }
    public bool FilterIvs { get; set; }

    public IEnumerable<FontFamilyInfo> ApplyBaseQuery(IEnumerable<FontFamilyInfo> fonts)
    {
        if (string.IsNullOrWhiteSpace(SearchText))
        {
            return fonts;
        }

        var terms = SearchText.Split([' ', '　'], StringSplitOptions.RemoveEmptyEntries);
        return fonts.Where(f => terms.All(term =>
            f.FamilyName.Contains(term, StringComparison.OrdinalIgnoreCase) ||
            f.AllFamilyNames.Any(n => n.Contains(term, StringComparison.OrdinalIgnoreCase)) ||
            (f.Vendor?.Contains(term, StringComparison.OrdinalIgnoreCase) == true) ||
            f.Typefaces.Any(tf =>
                tf.DisplayName.Contains(term, StringComparison.OrdinalIgnoreCase) ||
                (!string.IsNullOrEmpty(tf.FilePath) && Path.GetFileName(tf.FilePath).Contains(term, StringComparison.OrdinalIgnoreCase)) ||
                (!string.IsNullOrEmpty(tf.Vendor) && tf.Vendor.Contains(term, StringComparison.OrdinalIgnoreCase)))));
    }

    private static bool IsFiltered(string? value) => FontLabels.IsFiltered(value);

    public bool MatchesFamily(FontFamilyInfo fam, FontFilterType skipFilter = FontFilterType.None)
    {
        if (skipFilter != FontFilterType.Vendor && IsFiltered(SelectedVendor) && fam.Vendor != SelectedVendor) return false;
        if (skipFilter != FontFilterType.Category && IsFiltered(SelectedCategory) && fam.Category != SelectedCategory) return false;
        
        return fam.Typefaces.Any(tf => MatchesTypeface(tf, skipFilter));
    }

    public static bool MatchesCharSet(TypefaceInfo tf, string? charSet) => charSet switch
    {
        FontLabels.CharSetJis1 => tf.HasJisLevel1,
        FontLabels.CharSetJis2 => tf.HasJisLevel2,
        FontLabels.CharSetJis34 => tf.HasJisLevel3And4,
        FontLabels.CharSetEmoji => tf.HasEmoji,
        _ => true
    };

    /// <summary>
    /// ファミリー内の書体を段階的に絞り込むための条件を優先度順に列挙します。
    /// （言語 → 文字セット → 機能 → スタイル → 太さ → 字幅）
    /// </summary>
    public IEnumerable<Func<TypefaceInfo, bool>> GetTypefacePreferencePredicates()
    {
        if (IsFiltered(SelectedLanguage)) yield return tf => tf.Languages.Contains(SelectedLanguage);
        if (IsFiltered(SelectedCharSet)) yield return tf => MatchesCharSet(tf, SelectedCharSet);
        if (FilterNerdFonts) yield return tf => tf.HasNerdFonts;
        if (FilterLigatures) yield return tf => tf.HasLigatures;
        if (FilterSlashedZero) yield return tf => tf.HasSlashedZero;
        if (FilterVariableFont) yield return tf => tf.IsVariableFont;
        if (FilterIvs) yield return tf => tf.HasIvs;
        if (IsFiltered(SelectedStyle)) yield return tf => tf.Style.ToString() == SelectedStyle;
        if (IsFiltered(SelectedWeight)) yield return tf => tf.WeightDisplay == SelectedWeight;
        if (IsFiltered(SelectedStretch)) yield return tf => tf.Stretch.ToString() == SelectedStretch;
    }

    public bool MatchesTypeface(TypefaceInfo tf, FontFilterType skipFilter = FontFilterType.None)
    {
        if (skipFilter != FontFilterType.Weight && IsFiltered(SelectedWeight) && tf.WeightDisplay != SelectedWeight) return false;
        if (skipFilter != FontFilterType.Style && IsFiltered(SelectedStyle) && tf.Style.ToString() != SelectedStyle) return false;
        if (skipFilter != FontFilterType.Stretch && IsFiltered(SelectedStretch) && tf.Stretch.ToString() != SelectedStretch) return false;
        if (skipFilter != FontFilterType.Language && IsFiltered(SelectedLanguage) && !tf.Languages.Any(l => l == SelectedLanguage)) return false;
        if (skipFilter != FontFilterType.Spacing && IsFiltered(SelectedSpacing) && tf.Spacing != SelectedSpacing) return false;
        if (skipFilter != FontFilterType.FileFormat && IsFiltered(SelectedFileFormat) && tf.FileFormat != SelectedFileFormat) return false;
        if (skipFilter != FontFilterType.OutlineFormat && IsFiltered(SelectedOutlineFormat) && tf.OutlineFormat != SelectedOutlineFormat) return false;
        if (skipFilter != FontFilterType.InstallType && IsFiltered(SelectedInstallType) && tf.InstallType != SelectedInstallType) return false;
        if (skipFilter != FontFilterType.CharSet && IsFiltered(SelectedCharSet) && !MatchesCharSet(tf, SelectedCharSet)) return false;
        
        if (FilterNerdFonts && !tf.HasNerdFonts) return false;
        if (FilterLigatures && !tf.HasLigatures) return false;
        if (FilterSlashedZero && !tf.HasSlashedZero) return false;
        if (FilterVariableFont && !tf.IsVariableFont) return false;
        if (FilterIvs && !tf.HasIvs) return false;

        return true;
    }
}
