// Printer.cs - パケットおよび 16 進ダンプのフォーマッタ

using System;
using System.Buffers.Binary;
using System.Net;
using System.Text;

namespace RadiusTest
{
    // ------------------------------------------------------------------
    // パケットおよび 16 進ダンプのフォーマッタ
    // ------------------------------------------------------------------
    public static class Printer
    {
        /// <summary>
        /// ターミナルエスケープシーケンスインジェクション (CVE-2023-27536 類似) や制御文字による表示破壊を防ぐため、
        /// 印字不可能な制御文字および ANSI CSI/OSC シーケンスを安全な表記に無害化します。
        /// </summary>
        public static string SanitizeControlChars(string? s)
        {
            if (string.IsNullOrEmpty(s)) return "";
            var sb = new StringBuilder(s.Length);
            foreach (char c in s)
            {
                if (c == '\x1b') sb.Append("\\x1b");
                else if (c == '\0') sb.Append("\\0");
                else if (c == '\r') sb.Append("\\r");
                else if (c == '\n') sb.Append("\\n");
                else if (char.IsControl(c) && c != '\t') sb.Append($"\\x{(int)c:x2}");
                else sb.Append(c);
            }
            return sb.ToString();
        }

        public static string FormatValue(byte type, byte[] val)
        {
            if (!Dict.Attrs.TryGetValue(type, out var def))
            {
                return "0x" + ToHex(val);
            }
            try
            {
                switch (def.DataType)
                {
                    case "string":
                        return $"\"{SanitizeControlChars(Encoding.UTF8.GetString(val))}\"";
                    case "ipv4":
                        if (val.Length == 4) return new IPAddress(val).ToString();
                        break;
                    case "ipv6":
                        if (val.Length == 16) return new IPAddress(val).ToString();
                        break;
                    case "integer":
                        if (val.Length == 4)
                        {
                            uint n = BinaryPrimitives.ReadUInt32BigEndian(val);
                            if (def.Values != null && def.Values.TryGetValue((int)n, out var name))
                                return $"{n} ({name})";
                            return n.ToString();
                        }
                        break;
                    case "vsa":
                        if (val.Length >= 6)
                        {
                            uint vendor = BinaryPrimitives.ReadUInt32BigEndian(val.AsSpan(0, 4));
                            byte vtype = val[4];
                            int vlen = val[5];
                            bool validVlen = vlen >= 2 && vlen - 2 <= val.Length - 6;
                            int safeLen = Math.Max(0, Math.Min(vlen >= 2 ? vlen - 2 : val.Length - 6, val.Length - 6));
                            string vdata = "0x" + ToHex(val, 6, safeLen);
                            if (!validVlen) vdata += $" [警告: 異常長宣言 len={vlen}]";

                            if (vendor == VendorId.Microsoft)
                            {
                                string msName = Dict.GetMsSubName(vtype);
                                if ((vtype == MsVsaSubType.MsChapError || vtype == MsVsaSubType.MsChap2Success) && safeLen > 0)
                                    vdata = $"\"{SanitizeControlChars(Encoding.ASCII.GetString(val, 6, safeLen))}\"" + (!validVlen ? " [異常長]" : "");
                                return $"Microsoft [{msName}]: {vdata}";
                            }
                            return $"ベンダー={vendor}, サブタイプ={vtype}, {vdata}";
                        }
                        else
                        {
                            return $"0x{ToHex(val)} [警告: 短小 VSA ({val.Length} バイト < 6 バイト)]";
                        }
                }
            }
            catch { }
            return "0x" + ToHex(val);
        }

        public static string ToHex(byte[]? b, int off = 0, int len = -1)
        {
            if (b == null || b.Length == 0) return "";
            if (off < 0 || off > b.Length) return "";
            if (len < 0 || off + len > b.Length) len = b.Length - off;
            if (len <= 0) return "";
            return Convert.ToHexString(b, off, len).ToLowerInvariant();
        }

        public static string FormatHexDumpLine(byte[] b, int offset, string indent = "")
        {
            var sb = new StringBuilder(indent.Length + 76);
            sb.Append(indent);
            sb.Append(offset.ToString("x4")).Append("  ");
            for (int j = 0; j < 16; j++)
            {
                if (offset + j < b.Length) sb.Append(b[offset + j].ToString("x2")).Append(' ');
                else sb.Append("   ");
                if (j == 7) sb.Append(' ');
            }
            sb.Append(" |");
            for (int j = 0; j < 16 && (offset + j) < b.Length; j++)
            {
                byte c = b[offset + j];
                sb.Append(c >= 32 && c <= 126 ? (char)c : '.');
            }
            sb.Append('|');
            return sb.ToString();
        }

        public static string BuildHexDump(byte[] b, string indent = "")
        {
            var sb = new StringBuilder();
            for (int i = 0; i < b.Length; i += 16)
            {
                sb.AppendLine(FormatHexDumpLine(b, i, indent));
            }
            return sb.ToString();
        }

        public static void HexDump(byte[] b, string indent = "    ")
        {
            for (int i = 0; i < b.Length; i += 16)
            {
                Out.Line(ConsoleColor.DarkGray, FormatHexDumpLine(b, i, indent));
            }
        }

        public static event Action<RadiusPacket, string>? OnPacketInspected;

        public static void PrintPacket(RadiusPacket p, string label, bool showHex)
        {
            try { OnPacketInspected?.Invoke(p, label); } catch { }
            Out.Blank();
            Out.Line(ConsoleColor.Cyan, $"---- パケット詳細: {label} ({p.Raw.Length} バイト) ----");
            Out.Line(ConsoleColor.Gray, $"  コード         : {p.Code} ({Dict.CodeName(p.Code)})");
            Out.Line(ConsoleColor.Gray, $"  識別子 (ID)    : {p.Identifier}");
            Out.Line(ConsoleColor.Gray, $"  パケット長     : {p.Raw.Length}");
            Out.Line(ConsoleColor.Gray, $"  オーセンティケータ: {ToHex(p.Authenticator)}");
            Out.Line(ConsoleColor.Gray, $"  属性一覧 ({p.Attrs.Count}):");

            foreach (var a in p.Attrs)
            {
                string val = FormatValue(a.Type, a.Value);
                if (val.Length > 240) val = val[..240] + "...";
                Out.Line(ConsoleColor.Gray, $"    [{a.Type,3}] {Dict.Name(a.Type),-24} 長さ={a.Value.Length + 2,-3} {val}");
            }
            if (p.Malformed) Out.Line(ConsoleColor.Yellow, "    (属性リストのフォーマット異常 - パースを中断)");

            byte[] eap = p.Concat(RadiusAttrType.EapMessage);
            if (eap.Length > 0)
                Out.Line(ConsoleColor.Magenta, $"  EAP ペイロード ({eap.Length} バイト連結)");

            if (showHex)
            {
                Out.Line(ConsoleColor.Gray, "  16進ダンプ:");
                HexDump(p.Raw);
            }
            Out.Blank();
        }
    }
}
