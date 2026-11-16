namespace FontSelector.Models;

/// <summary>
/// フィルター値・メタデータ表示に使用する共通ラベル定数。
/// </summary>
public static class FontLabels
{
    /// <summary>フィルター未指定を表す選択肢</summary>
    public const string All = "すべて";

    /// <summary>判定不能なメタデータ値</summary>
    public const string Unknown = "不明";

    // ── 配置先 (Install Type) ──
    public const string InstallOsBundled = "OS標準付属";
    public const string InstallSystem = "システム";
    public const string InstallUser = "ユーザー";
    public const string InstallTemporary = "一時読み込み";

    // ── 文字セット (Character Set) ──
    public const string CharSetJis1 = "JIS第1水準 (常用漢字)";
    public const string CharSetJis2 = "JIS第2水準 (人名・旧字)";
    public const string CharSetJis34 = "JIS第3・第4水準 (JIS2004)";
    public const string CharSetEmoji = "絵文字 (Emoji)";

    /// <summary>フィルター値が有効（未指定・「すべて」以外）か判定します。</summary>
    public static bool IsFiltered(string? value) => !string.IsNullOrWhiteSpace(value) && value != All;
}
