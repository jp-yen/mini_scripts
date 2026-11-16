using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Media;
using FontSelector.Models;

namespace FontSelector.Services;

/// <summary>
/// Retrieves installed system fonts and enriches each TypefaceInfo with
/// metadata from GlyphTypeface and OpenType table analysis.
/// </summary>
public class FontService : IFontService
{
    // Cache OpenTypeReader per file path (many typefaces share the same file)
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, OpenTypeReader?> _otReaderCache = new();

    public IReadOnlyList<FontFamilyInfo> GetAllFonts(IProgress<(int current, int total, string fontName, int phase)>? progress = null)
    {
        return GetAllFontsAsync(progress).GetAwaiter().GetResult();
    }

    public async Task<IReadOnlyList<FontFamilyInfo>> GetAllFontsAsync(
        IProgress<(int current, int total, string fontName, int phase)>? progress = null,
        CancellationToken cancellationToken = default)
    {
        return await Task.Run(async () =>
        {
            cancellationToken.ThrowIfCancellationRequested();

            // ──────────────────────────────────────────────────
            // Phase 1: WPF font enumeration & 30ファイルごとの解析スレッド投入
            // ──────────────────────────────────────────────────
            var fontFamilies = Fonts.SystemFontFamilies.OrderBy(f => f.Source).ToList();
            var totalFamilies = fontFamilies.Count;
            var totalTypefaces = fontFamilies.Sum(f => f.GetTypefaces().Count);

            var familyMap = new Dictionary<string, List<TypefaceInfo>>();
            var familyNameMap = new Dictionary<string, string>();
            var batchTasks = new List<Task>();
            const int BatchSize = 30;
            var currentBatch = new List<(TypefaceInfo info, string filePath, int fontIndex)>();
            var processedTypefaceCount = 0;

            for (int i = 0; i < totalFamilies; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var fontFamily = fontFamilies[i];

                // ── Extract Localized Family Name (prefer ja-jp over en-us) ──
                var names = fontFamily.FamilyNames;
                var jaLang = System.Windows.Markup.XmlLanguage.GetLanguage("ja-jp");
                var enLang = System.Windows.Markup.XmlLanguage.GetLanguage("en-us");

                string familyName = names.TryGetValue(jaLang, out var jaName) ? jaName
                                  : names.TryGetValue(enLang, out var enName) ? enName
                                  : names.Values.FirstOrDefault() ?? fontFamily.Source;

                familyNameMap[fontFamily.Source] = familyName;
                progress?.Report((i + 1, totalFamilies, familyName, 1));

                var typefaces = new List<TypefaceInfo>();
                var seenKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

                foreach (var typeface in fontFamily.GetTypefaces())
                {
                    // 実体フォントファイルを持たない仮想フォント（Global Monospace 等）はスキップ
                    if (!typeface.TryGetGlyphTypeface(out var glyphTypeface))
                    {
                        Interlocked.Decrement(ref totalTypefaces);
                        continue;
                    }

                    // ── File path & TTC index (WPF FontUri access) ──
                    var (filePath, fontIndex) = FontClassifier.GetFilePathAndIndex(glyphTypeface);

                    // 同一スタイル（Weight, Style, Stretch, ファイルパス, TTCインデックス）の重複を排除
                    var key = $"{typeface.Weight.ToOpenTypeWeight()}|{typeface.Style}|{typeface.Stretch}|{filePath}#{fontIndex}";
                    if (!seenKeys.Add(key))
                    {
                        Interlocked.Decrement(ref totalTypefaces);
                        continue;
                    }

                    var (cleanVersion, rawVersion) = FontClassifier.GetVersion(glyphTypeface, familyName);

                    var info = new TypefaceInfo(fontFamily, familyName, typeface)
                    {
                        // ── Basic metadata (GlyphTypeface.CharacterToGlyphMap 等には触れず文字列属性のみ取得) ──
                        Vendor = FontClassifier.GetVendor(glyphTypeface),
                        Version = cleanVersion,
                        RawVersion = rawVersion,
                        FilePath = filePath,
                        FileFormat = FontClassifier.DetectFileFormat(filePath),
                        InstallType = FontClassifier.DetectInstallType(filePath)
                    };

                    typefaces.Add(info);
                    currentBatch.Add((info, filePath, fontIndex));
                }

                if (typefaces.Count > 0)
                {
                    familyMap[fontFamily.Source] = typefaces;
                }

                // 30ファイル読み込むごとにバックグラウンド解析スレッドへ投入
                if (currentBatch.Count >= BatchSize)
                {
                    EnqueueBatch(currentBatch);
                    currentBatch = new List<(TypefaceInfo info, string filePath, int fontIndex)>();
                }
            }

            // 残りのバッチがあれば投入
            if (currentBatch.Count > 0)
            {
                EnqueueBatch(currentBatch);
            }

            void EnqueueBatch(List<(TypefaceInfo info, string filePath, int fontIndex)> batchToRun)
            {
                batchTasks.Add(Task.Run(() => ProcessTypefaceBatch(batchToRun, fontName =>
                {
                    var cur = Interlocked.Increment(ref processedTypefaceCount);
                    var total = Volatile.Read(ref totalTypefaces);
                    progress?.Report((cur, Math.Max(cur, total), fontName, 2));
                }, cancellationToken), cancellationToken));
            }

            // 全ての解析スレッドが完了するのを待機
            await Task.WhenAll(batchTasks);

            // ──────────────────────────────────────────────────
            // Phase 3: メモリ解放とガベージコレクション
            // ──────────────────────────────────────────────────
            foreach (var reader in _otReaderCache.Values)
            {
                reader?.ReleaseTableBytes();
            }
            _otReaderCache.Clear();

            GC.Collect(2, GCCollectionMode.Aggressive, true, true);

            // ──────────────────────────────────────────────────
            // 全処理終了後、フォントをソート
            // ──────────────────────────────────────────────────
            var result = new List<FontFamilyInfo>();
            foreach (var fontFamily in fontFamilies)
            {
                if (familyMap.TryGetValue(fontFamily.Source, out var typefaces))
                {
                    var resolvedFamilyName = familyNameMap.TryGetValue(fontFamily.Source, out var name) ? name : fontFamily.Source;
                    result.Add(new FontFamilyInfo(resolvedFamilyName, typefaces, fontFamily.Source));
                }
            }

            return result.OrderBy(f => f.FamilyName, StringComparer.CurrentCultureIgnoreCase).ToList();
        }, cancellationToken);
    }

    private void ProcessTypefaceBatch(
        List<(TypefaceInfo info, string filePath, int fontIndex)> batch,
        Action<string> onProcessed,
        CancellationToken cancellationToken)
    {
        foreach (var (info, filePath, fontIndex) in batch)
        {
            if (cancellationToken.IsCancellationRequested) break;
            ProcessTypefaceItem(info, filePath, fontIndex);
            onProcessed(info.FamilyName);
        }
    }

    private void ProcessTypefaceItem(TypefaceInfo info, string filePath, int fontIndex)
    {
        var otReader = GetOpenTypeReader(filePath, fontIndex);
        if (otReader is not null)
        {
            EnrichTypefaceFromReader(info, otReader);
        }
    }

    private static void EnrichTypefaceFromReader(TypefaceInfo info, OpenTypeReader otReader)
    {
        // グリフ判定用の文字区間リストを設定（同一ファイルでインスタンス共有）
        info.CmapRanges = otReader.GetCmapRanges();

        // ── 太さ (Weight) の補正 ──
        var os2Weight = otReader.GetWeightClass();
        if (os2Weight >= 100 && info.Weight.ToOpenTypeWeight() < 100)
        {
            info.UpdateWeight(System.Windows.FontWeight.FromOpenTypeWeight(os2Weight));
        }

        info.Languages = FontClassifier.DetectLanguages(otReader);
        info.Spacing = FontClassifier.DetectSpacing(otReader);
        info.HasNerdFonts = FontClassifier.DetectNerdFonts(otReader);

        info.IsVariableFont = otReader.IsVariableFont;
        info.VariationAxes = otReader.GetVariationAxes();
        info.Category = FontClassifier.DetectCategory(otReader, info.FamilyName, info.Spacing);

        var features = otReader.GetAllFeatures();
        info.HasLigatures = features.Contains("liga") || features.Contains("calt");
        info.HasSlashedZero = features.Contains("zero");
        info.HasSmallCaps = features.Contains("smcp");
        info.HasOldStyleNumerals = features.Contains("onum");
        info.HasStylisticSets = features.Any(f => f.StartsWith("ss") && f.Length == 4 && char.IsDigit(f[2]));

        var outline = otReader.HasTable("CFF ") || otReader.HasTable("CFF2") ? "PostScript (CFF)"
                      : otReader.HasTable("glyf") ? "TrueType" : "不明";
        if (otReader.HasTable("GSUB") || otReader.HasTable("GPOS"))
        {
            outline = "OpenType Layout / " + outline;
        }
        info.OutlineFormat = outline;

        // ── 収録領域・文字種 ──
        info.HasIvs = otReader.HasFormat14Cmap;
        info.HasEmoji = otReader.HasEmojiGlyphs();
        info.HasJisLevel1 = FontClassifier.CheckJisLevel1(otReader);
        info.HasJisLevel2 = info.HasJisLevel1 && FontClassifier.CheckJisLevel2(otReader);
        info.HasJisLevel3And4 = info.HasJisLevel2 && FontClassifier.CheckJisLevel3And4(otReader);

        // ── 言語判定の精密化 (OS/2 CodePageRanges / 日本語固有フォント除外) ──
        FontClassifier.RefineLanguages(info, otReader);
    }

    public async Task<IReadOnlyList<FontFamilyInfo>> LoadLocalFontFilesAsync(
        IEnumerable<string> filePaths,
        CancellationToken cancellationToken = default)
    {
        var paths = filePaths
            .Where(p => !string.IsNullOrWhiteSpace(p) && File.Exists(p))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        return await Task.Run(() =>
        {
            var results = new List<FontFamilyInfo>();

            foreach (var filePath in paths)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var loaded = TryLoadSingleLocalFont(filePath);
                if (loaded is not null)
                {
                    results.Add(loaded);
                }
            }

            return (IReadOnlyList<FontFamilyInfo>)results;
        }, cancellationToken);
    }

    private static FontFamilyInfo? TryLoadSingleLocalFont(string filePath)
    {
        var otReader = OpenTypeReader.TryOpen(filePath, 0);
        var alias = $"LocalFont_{Guid.NewGuid():N}";
        TypefaceInfo? info = null;

        try
        {
            var glyphTypeface = new GlyphTypeface(new Uri(filePath));
            var names = glyphTypeface.FamilyNames;
            var jaCulture = System.Globalization.CultureInfo.GetCultureInfo("ja-JP");
            var enCulture = System.Globalization.CultureInfo.GetCultureInfo("en-US");

            string familyName = names.TryGetValue(jaCulture, out var jaName) ? jaName
                              : names.TryGetValue(enCulture, out var enName) ? enName
                              : names.Values.FirstOrDefault() ?? Path.GetFileNameWithoutExtension(filePath);

            var allNames = names.Values.Where(v => !string.IsNullOrWhiteSpace(v)).Distinct().ToList();
            var (cleanVersion, rawVersion) = FontClassifier.GetVersion(glyphTypeface, familyName);
            var wpfFamily = new FontFamily(new Uri(filePath).AbsoluteUri + "#" + familyName);

            info = new TypefaceInfo(wpfFamily, familyName, allNames, glyphTypeface.Weight, glyphTypeface.Style, glyphTypeface.Stretch)
            {
                Vendor = FontClassifier.GetVendor(glyphTypeface),
                Version = cleanVersion,
                RawVersion = rawVersion,
                FilePath = filePath,
                FileFormat = FontClassifier.DetectFileFormat(filePath),
                InstallType = "一時読み込み",
                IsLocalFile = true,
                LocalFontAlias = alias
            };
        }
        catch
        {
            // GlyphTypeface が開けないフォント（CBDT/CBLC 専用フォント等）は OpenTypeReader のみで構築
            if (otReader is null) return null;

            var (nameFamily, subfamily, rawVer, vendor) = otReader.GetNameMetadata();
            var familyName = !string.IsNullOrWhiteSpace(nameFamily)
                ? nameFamily
                : Path.GetFileNameWithoutExtension(filePath);

            var os2Weight = otReader.GetWeightClass();
            var weight = os2Weight is >= 100 and <= 999
                ? System.Windows.FontWeight.FromOpenTypeWeight(os2Weight)
                : System.Windows.FontWeights.Normal;

            var style = System.Windows.FontStyles.Normal;
            if (!string.IsNullOrEmpty(subfamily))
            {
                if (subfamily.Contains("Italic", StringComparison.OrdinalIgnoreCase))
                    style = System.Windows.FontStyles.Italic;
                else if (subfamily.Contains("Oblique", StringComparison.OrdinalIgnoreCase))
                    style = System.Windows.FontStyles.Oblique;
            }

            info = new TypefaceInfo(new FontFamily(familyName), familyName, [familyName], weight, style, System.Windows.FontStretches.Normal)
            {
                Vendor = vendor ?? string.Empty,
                Version = FontClassifier.CleanVersionString(rawVer, [familyName]),
                RawVersion = rawVer ?? string.Empty,
                FilePath = filePath,
                FileFormat = FontClassifier.DetectFileFormat(filePath),
                InstallType = "一時読み込み",
                IsLocalFile = true,
                LocalFontAlias = alias
            };
        }

        if (otReader is not null)
        {
            EnrichTypefaceFromReader(info, otReader);
            otReader.ReleaseTableBytes();
        }

        return new FontFamilyInfo(info.FamilyName, [info], filePath);
    }

    private OpenTypeReader? GetOpenTypeReader(string filePath, int fontIndex)
    {
        if (string.IsNullOrEmpty(filePath)) return null;

        var cacheKey = $"{filePath}#{fontIndex}";
        return _otReaderCache.GetOrAdd(cacheKey, _ => OpenTypeReader.TryOpen(filePath, fontIndex));
    }
}
