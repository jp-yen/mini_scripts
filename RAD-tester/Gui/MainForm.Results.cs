// MainForm.Results.cs - 実行結果の表示 (進行リスト / パケット詳細 / ログ)

using System;
using System.Drawing;
using System.Text;
using System.Windows.Forms;

namespace RadiusTest
{
    public partial class MainForm
    {
        private void ClearResultViews()
        {
            lvProgress.Items.Clear();
            _capturedPackets.Clear();
            lbPackets.Items.Clear();
            tvPacket.Nodes.Clear();
            rtbHex.Clear();
            rtbLog.Clear();
            lblPktFlowVal.Text = "-";
            lblPktDetailVal.Text = "-";
        }

        private void AddProgressRow(ProgressEntry e)
        {
            var item = new ListViewItem((lvProgress.Items.Count + 1).ToString());
            item.SubItems.Add(e.Phase);
            item.SubItems.Add(e.State.ToString());
            item.SubItems.Add(string.IsNullOrEmpty(e.Flow) ? "-" : e.Flow);
            item.SubItems.Add(e.ElapsedMs.ToString());
            item.SubItems.Add(e.Msg);

            if (e.State == PState.Fail)
            {
                item.BackColor = Color.FromArgb(255, 235, 235); // 失敗: 淡い赤
            }
            else if (e.State == PState.Warn)
            {
                item.BackColor = Color.FromArgb(255, 255, 225); // 警告: 淡い黄
            }
            else if (e.State == PState.Skip)
            {
                item.BackColor = Color.FromArgb(245, 245, 245); // スキップ: 淡いグレー
            }
            else
            {
                // データ準備 / 送信 / 受信 / 結果・検証の色分け
                bool isSend = e.Phase == "SEND" || e.Flow.Contains("-->") || e.Msg.Contains("送信") || e.Msg.Contains("返信");
                bool isRecv = e.Phase == "RECV" || e.Flow.Contains("<--") || e.Msg.Contains("受信");
                bool isBuild = e.Phase == "BUILD" || e.Msg.Contains("準備") || e.Msg.Contains("構築") || e.Msg.Contains("開始");

                if (e.Phase == "BUILD" || (isBuild && !isSend && !isRecv))
                {
                    item.BackColor = Color.FromArgb(246, 242, 254); // 準備: 淡いラベンダー/パープル
                }
                else if (isSend)
                {
                    item.BackColor = Color.FromArgb(232, 244, 254); // 送信: 淡いブルー
                }
                else if (isRecv)
                {
                    item.BackColor = Color.FromArgb(234, 252, 234); // 受信: 淡いグリーン
                }
                else if (e.Phase == "RESULT" || e.Phase == "VERIFY")
                {
                    item.BackColor = Color.FromArgb(240, 255, 244); // 結果・検証: 淡いミントグリーン
                }
                else
                {
                    item.BackColor = Color.White;
                }
            }

            lvProgress.Items.Add(item);
            item.EnsureVisible();
        }

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        private static extern IntPtr SendMessage(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);
        private const int WM_SETREDRAW = 0x000B;

        private void DisplayPacketDetail(RadiusPacket p, string label, string flow, string detail)
        {
            lblPktFlowVal.Text = string.IsNullOrEmpty(flow) ? "-" : flow;
            lblPktDetailVal.Text = string.IsNullOrEmpty(detail) ? label : detail;

            tvPacket.BeginUpdate();
            tvPacket.Nodes.Clear();

            var root = tvPacket.Nodes.Add($"パケット: {label} ({p.Raw.Length} バイト)");

            var codeNode = root.Nodes.Add($"コード (Code): {p.Code} ({Dict.CodeName(p.Code)})");
            if (p.Raw.Length >= 1) codeNode.Tag = (0, 1);

            var idNode = root.Nodes.Add($"識別子 (ID): {p.Identifier}");
            if (p.Raw.Length >= 2) idNode.Tag = (1, 1);

            var lenNode = root.Nodes.Add($"パケット長: {p.Raw.Length}");
            if (p.Raw.Length >= 4) lenNode.Tag = (2, 2);

            var authNode = root.Nodes.Add($"Authenticator: {Printer.ToHex(p.Authenticator)}");
            if (p.Raw.Length >= 20) authNode.Tag = (4, 16);

            var attrRoot = root.Nodes.Add($"属性一覧 ({p.Attrs.Count} 件)");
            if (p.Raw.Length > 20) attrRoot.Tag = (20, p.Raw.Length - 20);

            int curOffset = 20;
            foreach (var a in p.Attrs)
            {
                int attrTotalLen = 2 + a.Value.Length;
                int safeOffset = Math.Min(curOffset, p.Raw.Length);
                int safeLen = Math.Max(0, Math.Min(attrTotalLen, p.Raw.Length - safeOffset));

                string val = Printer.FormatValue(a.Type, a.Value);
                var attrNode = attrRoot.Nodes.Add($"[{a.Type,3}] {Dict.Name(a.Type)} ({a.Value.Length} バイト) = {val}");
                if (safeLen > 0)
                {
                    attrNode.Tag = (safeOffset, safeLen);
                }
                curOffset += attrTotalLen;
            }

            root.ExpandAll();
            tvPacket.EndUpdate();

            // HEX ダンプの生成 (Printer と共通化)
            rtbHex.Text = Printer.BuildHexDump(p.Raw);
        }

        private void HighlightHexRange(int byteOffset, int byteLength)
        {
            if (rtbHex.TextLength == 0) return;

            if (rtbHex.IsHandleCreated)
                SendMessage(rtbHex.Handle, WM_SETREDRAW, IntPtr.Zero, IntPtr.Zero);

            try
            {
                // 全体のハイライトを初期状態にリセット
                rtbHex.SelectAll();
                rtbHex.SelectionBackColor = rtbHex.BackColor;
                rtbHex.SelectionColor = Color.FromArgb(30, 30, 30);

                if (byteOffset < 0 || byteLength <= 0)
                {
                    rtbHex.Select(0, 0);
                    return;
                }

                int startByte = byteOffset;
                int endByte = byteOffset + byteLength - 1;
                int startRow = startByte / 16;
                int endRow = endByte / 16;
                int firstCharIndex = -1;

                Color highlightBack = Color.FromArgb(255, 230, 120); // 視認性の高いイエロー
                Color highlightFore = Color.FromArgb(0, 0, 0);

                for (int row = startRow; row <= endRow; row++)
                {
                    int lineStart = rtbHex.GetFirstCharIndexFromLine(row);
                    if (lineStart < 0) break;

                    int startCol = (row == startRow) ? (startByte % 16) : 0;
                    int endCol = (row == endRow) ? (endByte % 16) : 15;

                    // 1. HEX 部分の強調 (先頭オフセット 6 文字 + 各バイト 3 文字 + 8バイト目の区切り空白 1 文字)
                    int hexStart = lineStart + 6 + startCol * 3 + (startCol >= 8 ? 1 : 0);
                    int hexEnd = lineStart + 6 + endCol * 3 + (endCol >= 8 ? 1 : 0) + 2;
                    int hexLen = hexEnd - hexStart;

                    if (hexStart + hexLen <= rtbHex.TextLength)
                    {
                        if (firstCharIndex < 0) firstCharIndex = hexStart;
                        rtbHex.Select(hexStart, hexLen);
                        rtbHex.SelectionBackColor = highlightBack;
                        rtbHex.SelectionColor = highlightFore;
                    }

                    // 2. 右側 ASCII 部分の強調 (先頭オフセット 57 文字 + 各バイト 1 文字)
                    int asciiStart = lineStart + 57 + startCol;
                    int asciiLen = endCol - startCol + 1;
                    if (asciiStart + asciiLen <= rtbHex.TextLength)
                    {
                        rtbHex.Select(asciiStart, asciiLen);
                        rtbHex.SelectionBackColor = highlightBack;
                        rtbHex.SelectionColor = highlightFore;
                    }
                }

                if (firstCharIndex >= 0)
                {
                    rtbHex.Select(firstCharIndex, 0);
                    rtbHex.ScrollToCaret();
                }
                else
                {
                    rtbHex.Select(0, 0);
                }
            }
            finally
            {
                if (rtbHex.IsHandleCreated)
                {
                    SendMessage(rtbHex.Handle, WM_SETREDRAW, (IntPtr)1, IntPtr.Zero);
                    rtbHex.Invalidate();
                }
            }
        }

        private static Color MapConsoleColor(ConsoleColor c) => c switch
        {
            ConsoleColor.Green => Color.FromArgb(0, 128, 0),       // 濃い緑 (Ok)
            ConsoleColor.Red => Color.FromArgb(192, 0, 0),          // 濃い赤 (Fail/エラー)
            ConsoleColor.Yellow => Color.FromArgb(160, 110, 0),     // アンバー/茶黄 (Warn)
            ConsoleColor.Cyan => Color.FromArgb(0, 110, 150),       // 落ち着いた青緑/シアン (Info)
            ConsoleColor.Magenta => Color.FromArgb(136, 0, 136),    // 濃いマゼンタ
            ConsoleColor.DarkGray => Color.FromArgb(120, 120, 120), // グレー (補足情報)
            ConsoleColor.Gray => Color.FromArgb(80, 80, 80),        // 標準テキスト
            _ => Color.FromArgb(30, 30, 30)                         // 通常テキスト (濃いグレー/黒)
        };

        public void AppendLog(ConsoleColor c, string text)
        {
            if (this.IsDisposed || !this.IsHandleCreated) return;
            this.BeginInvoke((MethodInvoker)(() =>
            {
                rtbLog.SelectionStart = rtbLog.TextLength;
                rtbLog.SelectionLength = 0;
                rtbLog.SelectionColor = MapConsoleColor(c);
                rtbLog.AppendText(text);
                rtbLog.ScrollToCaret();
            }));
        }

        public void AppendLogLine(Seg[] line)
        {
            if (this.IsDisposed || !this.IsHandleCreated) return;
            this.BeginInvoke((MethodInvoker)(() =>
            {
                if (line.Length == 0 || (line.Length == 1 && string.IsNullOrEmpty(line[0].T)))
                {
                    rtbLog.AppendText("\n");
                    return;
                }

                if (line.Length == 1)
                {
                    rtbLog.SelectionStart = rtbLog.TextLength;
                    rtbLog.SelectionLength = 0;
                    rtbLog.SelectionColor = MapConsoleColor(line[0].C);
                    rtbLog.AppendText(line[0].T + "\n");
                }
                else
                {
                    foreach (var s in line)
                    {
                        if (string.IsNullOrEmpty(s.T)) continue;
                        rtbLog.SelectionStart = rtbLog.TextLength;
                        rtbLog.SelectionLength = 0;
                        rtbLog.SelectionColor = MapConsoleColor(s.C);
                        rtbLog.AppendText(s.T);
                    }
                    rtbLog.AppendText("\n");
                }
                rtbLog.ScrollToCaret();
            }));
        }

        private class GuiOutputSink : IOutput
        {
            private readonly MainForm _form;
            public GuiOutputSink(MainForm form) { _form = form; }

            public void Write(Seg[] line)
            {
                _form.AppendLogLine(line);
            }
        }
    }
}
