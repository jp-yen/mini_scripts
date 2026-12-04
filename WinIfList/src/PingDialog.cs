using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Windows.Forms;

namespace WinIfList
{
    public enum PingLineKind
    {
        Other,
        Reply,
        TimeoutOrError
    }

    public class PingSourceOption
    {
        public string IpAddress { get; set; }
        public string DisplayText { get; set; }
        public bool IsIPv6 { get; set; }

        public PingSourceOption(string ipAddress, string displayText, bool isIPv6)
        {
            IpAddress = ipAddress ?? string.Empty;
            DisplayText = displayText ?? string.Empty;
            IsIPv6 = isIPv6;
        }

        public override string ToString()
        {
            return DisplayText;
        }
    }

    public class PingDialog : Form
    {
        private static readonly Regex TargetAllowedRegex = new Regex("^[A-Za-z0-9.\\-:_%]+$", RegexOptions.Compiled);
        private static readonly Regex ReplyTimeRegex = new Regex("(?:time|時間)\\s*([<=])\\s*(\\d+)\\s*ms", RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private readonly AdapterInfo _selectedAdapter;
        private readonly List<AdapterInfo> _allAdapters;
        private readonly Action<string> _onLog;

        private ComboBox _targetCombo;
        private Button _presetGwButton;
        private Button _presetDnsButton;
        private Button _presetGoogleDnsButton;
        private Button _presetCloudflareDnsButton;
        private Button _presetGoogleHostButton;

        private ComboBox _sourceCombo;
        private NumericUpDown _countUpDown;
        private CheckBox _continuousCheck;
        private NumericUpDown _timeoutUpDown;
        private NumericUpDown _sizeUpDown;
        private CheckBox _dontFragmentCheck;
        private ComboBox _ipVersionCombo;

        private Button _startButton;
        private Button _stopButton;
        private Button _clearButton;
        private Button _copyButton;
        private Button _closeButton;

        private Label _statusBadge;
        private Label _statsLabel;
        private TextBox _outputBox;
        private ToolTip _toolTip;

        private readonly object _procLock = new object();
        private Process _pingProcess;
        private bool _isRunning;
        private bool _stopRequested;
        private string _activeTarget;

        private int _sentCount;
        private int _receivedCount;
        private int _lostCount;
        private int _minRtt;
        private int _maxRtt;
        private long _sumRtt;
        private bool _hasRtt;

        public PingDialog(AdapterInfo selectedAdapter, List<AdapterInfo> allAdapters, Action<string> onLog)
        {
            _selectedAdapter = selectedAdapter;
            _allAdapters = allAdapters ?? new List<AdapterInfo>();
            _onLog = onLog;
            _activeTarget = string.Empty;

            InitializeUi();
            PopulatePresetsAndSources();
            ResetStats();
            UpdateUiState();
        }

        public static string StripCidrSuffix(string ipWithMask)
        {
            if (string.IsNullOrEmpty(ipWithMask))
            {
                return string.Empty;
            }
            int slash = ipWithMask.IndexOf('/');
            if (slash > 0)
            {
                return ipWithMask.Substring(0, slash).Trim();
            }
            return ipWithMask.Trim();
        }

        public static bool TryValidateTarget(string rawTarget, out string target, out string errorMessage)
        {
            target = (rawTarget ?? string.Empty).Trim();
            errorMessage = string.Empty;

            if (string.IsNullOrEmpty(target))
            {
                errorMessage = "送信先の IP アドレスまたはホスト名を入力してください。";
                return false;
            }

            if (target.StartsWith("-") || target.StartsWith("/"))
            {
                errorMessage = "送信先に '-' または '/' から始まる値は指定できません。";
                return false;
            }

            if (!TargetAllowedRegex.IsMatch(target))
            {
                errorMessage = "送信先に使用できない文字が含まれています（英数字と . - : _ % のみ指定できます）。";
                return false;
            }

            return true;
        }

        public static string BuildPingArguments(
            string target,
            bool continuous,
            int count,
            int timeoutMs,
            int bufferSize,
            bool dontFragment,
            int ipVersionMode,
            string sourceIp,
            bool sourceIsIPv6)
        {
            List<string> args = new List<string>();

            bool hasSource = !string.IsNullOrEmpty(sourceIp);
            bool effectiveIPv6 = (ipVersionMode == 2) || (ipVersionMode == 0 && hasSource && sourceIsIPv6);
            bool effectiveIPv4 = (ipVersionMode == 1) || (ipVersionMode == 0 && hasSource && !sourceIsIPv6);

            if (effectiveIPv4)
            {
                args.Add("-4");
            }
            else if (effectiveIPv6)
            {
                args.Add("-6");
            }

            if (hasSource)
            {
                args.Add("-S");
                args.Add(sourceIp);
            }

            if (continuous)
            {
                args.Add("-t");
            }
            else
            {
                int safeCount = count < 1 ? 1 : count;
                args.Add("-n");
                args.Add(safeCount.ToString());
            }

            int safeTimeout = timeoutMs < 100 ? 100 : timeoutMs;
            args.Add("-w");
            args.Add(safeTimeout.ToString());

            int safeSize = bufferSize < 0 ? 0 : bufferSize;
            args.Add("-l");
            args.Add(safeSize.ToString());

            if (dontFragment && !effectiveIPv6)
            {
                args.Add("-f");
            }

            args.Add(target);
            return string.Join(" ", args.ToArray());
        }

        public static PingLineKind ParsePingOutputLine(string line, out int rttMs)
        {
            rttMs = -1;
            if (string.IsNullOrWhiteSpace(line))
            {
                return PingLineKind.Other;
            }

            string trimmed = line.Trim();
            bool hasReplyPrefix =
                trimmed.IndexOf("Reply from", StringComparison.OrdinalIgnoreCase) >= 0 ||
                trimmed.IndexOf("からの応答:", StringComparison.OrdinalIgnoreCase) >= 0;

            if (hasReplyPrefix)
            {
                Match m = ReplyTimeRegex.Match(trimmed);
                if (m.Success)
                {
                    string comparator = m.Groups[1].Value;
                    int parsed;
                    if (int.TryParse(m.Groups[2].Value, out parsed))
                    {
                        rttMs = (comparator == "<") ? 0 : parsed;
                    }
                    return PingLineKind.Reply;
                }
            }

            string[] errorMarkers = new string[]
            {
                "Request timed out",
                "要求がタイムアウトしました",
                "Destination host unreachable",
                "宛先ホストに到達できません",
                "Destination net unreachable",
                "宛先ネットワークに到達できません",
                "TTL expired in transit",
                "転送中に TTL が期限切れ",
                "General failure",
                "一般的な障害",
                "Packet needs to be fragmented",
                "パケットの断片化が必要",
                "Transmit failed",
                "送信に失敗しました",
                "could not find host",
                "ping 要求ではホスト"
            };

            for (int i = 0; i < errorMarkers.Length; i++)
            {
                if (trimmed.IndexOf(errorMarkers[i], StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    return PingLineKind.TimeoutOrError;
                }
            }

            return PingLineKind.Other;
        }

        private void InitializeUi()
        {
            this.Text = (_selectedAdapter != null && !string.IsNullOrEmpty(_selectedAdapter.Name))
                ? string.Format("Ping 試験 - {0}", _selectedAdapter.Name)
                : "Ping 試験";
            this.Size = new Size(760, 560);
            this.MinimumSize = new Size(660, 440);
            this.StartPosition = FormStartPosition.CenterParent;
            this.Font = new Font("Yu Gothic UI", 9.5f, FontStyle.Regular);
            this.BackColor = Color.White;
            this.KeyPreview = true;

            _toolTip = new ToolTip();

            // Top settings container
            Panel settingsPanel = new Panel();
            settingsPanel.Dock = DockStyle.Top;
            settingsPanel.AutoSize = true;
            settingsPanel.AutoSizeMode = AutoSizeMode.GrowAndShrink;
            settingsPanel.BackColor = Color.FromArgb(248, 249, 251);
            settingsPanel.Padding = new Padding(12, 10, 12, 10);
            settingsPanel.Paint += delegate(object sender, PaintEventArgs e)
            {
                using (Pen p = new Pen(Color.FromArgb(226, 232, 240)))
                {
                    e.Graphics.DrawLine(p, 0, settingsPanel.Height - 1, settingsPanel.Width, settingsPanel.Height - 1);
                }
            };

            TableLayoutPanel layout = new TableLayoutPanel();
            layout.Dock = DockStyle.Fill;
            layout.AutoSize = true;
            layout.AutoSizeMode = AutoSizeMode.GrowAndShrink;
            layout.ColumnCount = 2;
            layout.RowCount = 4;
            layout.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
            layout.Margin = new Padding(0);
            layout.Padding = new Padding(0);

            // Row 0: Target & presets
            Label targetLabel = CreateRowLabel("送信先:");
            FlowLayoutPanel targetFlow = new FlowLayoutPanel();
            targetFlow.Dock = DockStyle.Fill;
            targetFlow.AutoSize = true;
            targetFlow.AutoSizeMode = AutoSizeMode.GrowAndShrink;
            targetFlow.WrapContents = true;
            targetFlow.Margin = new Padding(0, 0, 0, 4);

            _targetCombo = new ComboBox();
            _targetCombo.DropDownStyle = ComboBoxStyle.DropDown;
            _targetCombo.Width = 235;
            _targetCombo.Margin = new Padding(0, 1, 6, 2);

            _presetGwButton = CreatePresetButton("GW", 46);
            _presetDnsButton = CreatePresetButton("DNS", 48);
            _presetGoogleDnsButton = CreatePresetButton("8.8.8.8", 64);
            _presetCloudflareDnsButton = CreatePresetButton("1.1.1.1", 64);
            _presetGoogleHostButton = CreatePresetButton("google.com", 88);

            _presetGoogleDnsButton.Click += delegate { _targetCombo.Text = "8.8.8.8"; };
            _presetCloudflareDnsButton.Click += delegate { _targetCombo.Text = "1.1.1.1"; };
            _presetGoogleHostButton.Click += delegate { _targetCombo.Text = "google.com"; };

            targetFlow.Controls.Add(_targetCombo);
            targetFlow.Controls.Add(_presetGwButton);
            targetFlow.Controls.Add(_presetDnsButton);
            targetFlow.Controls.Add(_presetGoogleDnsButton);
            targetFlow.Controls.Add(_presetCloudflareDnsButton);
            targetFlow.Controls.Add(_presetGoogleHostButton);

            layout.Controls.Add(targetLabel, 0, 0);
            layout.Controls.Add(targetFlow, 1, 0);

            // Row 1: Source IP
            Label sourceLabel = CreateRowLabel("送信元 IP (-S):");
            _sourceCombo = new ComboBox();
            _sourceCombo.DropDownStyle = ComboBoxStyle.DropDownList;
            _sourceCombo.Dock = DockStyle.Fill;
            _sourceCombo.Margin = new Padding(0, 2, 0, 6);
            _sourceCombo.SelectedIndexChanged += delegate { UpdateDontFragmentAvailability(); };

            layout.Controls.Add(sourceLabel, 0, 1);
            layout.Controls.Add(_sourceCombo, 1, 1);

            // Row 2: Options
            Label optLabel = CreateRowLabel("オプション:");
            FlowLayoutPanel optFlow = new FlowLayoutPanel();
            optFlow.Dock = DockStyle.Fill;
            optFlow.AutoSize = true;
            optFlow.AutoSizeMode = AutoSizeMode.GrowAndShrink;
            optFlow.WrapContents = true;
            optFlow.Margin = new Padding(0, 0, 0, 4);

            Label countLabel = CreateInlineLabel("回数:");
            _countUpDown = new NumericUpDown();
            _countUpDown.Minimum = 1;
            _countUpDown.Maximum = 9999;
            _countUpDown.Value = 4;
            _countUpDown.Width = 60;
            _countUpDown.Margin = new Padding(0, 1, 10, 2);

            _continuousCheck = new CheckBox();
            _continuousCheck.Text = "連続実行 (-t)";
            _continuousCheck.AutoSize = true;
            _continuousCheck.Margin = new Padding(0, 4, 12, 2);
            _continuousCheck.CheckedChanged += delegate { UpdateUiState(); };

            Label timeoutLabel = CreateInlineLabel("タイムアウト(ms):");
            _timeoutUpDown = new NumericUpDown();
            _timeoutUpDown.Minimum = 100;
            _timeoutUpDown.Maximum = 30000;
            _timeoutUpDown.Increment = 500;
            _timeoutUpDown.Value = 1000;
            _timeoutUpDown.Width = 68;
            _timeoutUpDown.Margin = new Padding(0, 1, 10, 2);

            Label sizeLabel = CreateInlineLabel("サイズ(B):");
            _sizeUpDown = new NumericUpDown();
            _sizeUpDown.Minimum = 0;
            _sizeUpDown.Maximum = 65500;
            _sizeUpDown.Increment = 32;
            _sizeUpDown.Value = 32;
            _sizeUpDown.Width = 66;
            _sizeUpDown.Margin = new Padding(0, 1, 10, 2);

            _dontFragmentCheck = new CheckBox();
            _dontFragmentCheck.Text = "分割禁止 (-f)";
            _dontFragmentCheck.AutoSize = true;
            _dontFragmentCheck.Margin = new Padding(0, 4, 12, 2);

            Label ipVerLabel = CreateInlineLabel("IP:");
            _ipVersionCombo = new ComboBox();
            _ipVersionCombo.DropDownStyle = ComboBoxStyle.DropDownList;
            _ipVersionCombo.Width = 92;
            _ipVersionCombo.Margin = new Padding(0, 1, 0, 2);
            _ipVersionCombo.Items.Add("自動");
            _ipVersionCombo.Items.Add("IPv4 (-4)");
            _ipVersionCombo.Items.Add("IPv6 (-6)");
            _ipVersionCombo.SelectedIndex = 0;
            _ipVersionCombo.SelectedIndexChanged += delegate { UpdateDontFragmentAvailability(); };

            optFlow.Controls.Add(countLabel);
            optFlow.Controls.Add(_countUpDown);
            optFlow.Controls.Add(_continuousCheck);
            optFlow.Controls.Add(timeoutLabel);
            optFlow.Controls.Add(_timeoutUpDown);
            optFlow.Controls.Add(sizeLabel);
            optFlow.Controls.Add(_sizeUpDown);
            optFlow.Controls.Add(_dontFragmentCheck);
            optFlow.Controls.Add(ipVerLabel);
            optFlow.Controls.Add(_ipVersionCombo);

            layout.Controls.Add(optLabel, 0, 2);
            layout.Controls.Add(optFlow, 1, 2);

            // Row 3: Action buttons
            Label actionLabel = CreateRowLabel("操作:");
            FlowLayoutPanel actionFlow = new FlowLayoutPanel();
            actionFlow.Dock = DockStyle.Fill;
            actionFlow.AutoSize = true;
            actionFlow.AutoSizeMode = AutoSizeMode.GrowAndShrink;
            actionFlow.WrapContents = true;
            actionFlow.Margin = new Padding(0, 2, 0, 0);

            _startButton = new Button();
            _startButton.Text = "開始";
            _startButton.Width = 88;
            _startButton.Height = 30;
            _startButton.BackColor = Color.FromArgb(37, 99, 235);
            _startButton.ForeColor = Color.White;
            _startButton.FlatStyle = FlatStyle.Flat;
            _startButton.FlatAppearance.BorderSize = 0;
            _startButton.Font = new Font(this.Font, FontStyle.Bold);
            _startButton.Cursor = Cursors.Hand;
            _startButton.Margin = new Padding(0, 0, 6, 0);
            _startButton.Click += delegate { StartPing(); };

            _stopButton = CreateActionButton("停止", 78);
            _stopButton.Click += delegate { StopPing(); };

            _clearButton = CreateActionButton("クリア", 76);
            _clearButton.Click += delegate { ClearOutput(); };

            _copyButton = CreateActionButton("結果をコピー", 108);
            _copyButton.Click += delegate { CopyOutput(); };

            _closeButton = CreateActionButton("閉じる", 76);
            _closeButton.Click += delegate { this.Close(); };

            actionFlow.Controls.Add(_startButton);
            actionFlow.Controls.Add(_stopButton);
            actionFlow.Controls.Add(_clearButton);
            actionFlow.Controls.Add(_copyButton);
            actionFlow.Controls.Add(_closeButton);

            layout.Controls.Add(actionLabel, 0, 3);
            layout.Controls.Add(actionFlow, 1, 3);

            settingsPanel.Controls.Add(layout);

            // Summary bar
            Panel summaryPanel = new Panel();
            summaryPanel.Dock = DockStyle.Top;
            summaryPanel.Height = 32;
            summaryPanel.BackColor = Color.White;
            summaryPanel.Padding = new Padding(12, 5, 12, 5);
            summaryPanel.Paint += delegate(object sender, PaintEventArgs e)
            {
                using (Pen p = new Pen(Color.FromArgb(226, 232, 240)))
                {
                    e.Graphics.DrawLine(p, 0, summaryPanel.Height - 1, summaryPanel.Width, summaryPanel.Height - 1);
                }
            };

            _statusBadge = new Label();
            _statusBadge.AutoSize = true;
            _statusBadge.Dock = DockStyle.Left;
            _statusBadge.TextAlign = ContentAlignment.MiddleLeft;
            _statusBadge.Font = new Font(this.Font, FontStyle.Bold);
            _statusBadge.Padding = new Padding(0, 0, 12, 0);

            _statsLabel = new Label();
            _statsLabel.Dock = DockStyle.Fill;
            _statsLabel.TextAlign = ContentAlignment.MiddleLeft;
            _statsLabel.ForeColor = Color.FromArgb(51, 65, 85);

            summaryPanel.Controls.Add(_statsLabel);
            summaryPanel.Controls.Add(_statusBadge);

            // Output log TextBox
            Panel outputContainer = new Panel();
            outputContainer.Dock = DockStyle.Fill;
            outputContainer.Padding = new Padding(10, 8, 10, 10);
            outputContainer.BackColor = Color.White;

            _outputBox = new TextBox();
            _outputBox.Dock = DockStyle.Fill;
            _outputBox.Multiline = true;
            _outputBox.ReadOnly = true;
            _outputBox.ScrollBars = ScrollBars.Both;
            _outputBox.WordWrap = false;
            _outputBox.BackColor = Color.FromArgb(250, 250, 252);
            _outputBox.ForeColor = Color.FromArgb(15, 23, 42);
            _outputBox.Font = new Font("Consolas", 9.5f, FontStyle.Regular);
            outputContainer.Controls.Add(_outputBox);

            // Reverse Dock.Top addition order
            this.Controls.Add(outputContainer);
            this.Controls.Add(summaryPanel);
            this.Controls.Add(settingsPanel);

            this.AcceptButton = _startButton;
            this.CancelButton = _closeButton;
        }

        private Label CreateRowLabel(string text)
        {
            Label lbl = new Label();
            lbl.Text = text;
            lbl.AutoSize = true;
            lbl.Anchor = AnchorStyles.Left;
            lbl.Margin = new Padding(0, 5, 10, 4);
            lbl.ForeColor = Color.FromArgb(51, 65, 85);
            return lbl;
        }

        private Label CreateInlineLabel(string text)
        {
            Label lbl = new Label();
            lbl.Text = text;
            lbl.AutoSize = true;
            lbl.Margin = new Padding(0, 5, 4, 2);
            lbl.ForeColor = Color.FromArgb(51, 65, 85);
            return lbl;
        }

        private Button CreatePresetButton(string text, int width)
        {
            Button btn = new Button();
            btn.Text = text;
            btn.Width = width;
            btn.Height = 25;
            btn.FlatStyle = FlatStyle.System;
            btn.Margin = new Padding(0, 0, 4, 2);
            return btn;
        }

        private Button CreateActionButton(string text, int width)
        {
            Button btn = new Button();
            btn.Text = text;
            btn.Width = width;
            btn.Height = 30;
            btn.FlatStyle = FlatStyle.System;
            btn.Margin = new Padding(0, 0, 6, 0);
            return btn;
        }

        private void PopulatePresetsAndSources()
        {
            List<string> targetCandidates = new List<string>();
            HashSet<string> seenTargets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            string primaryGw = string.Empty;
            string primaryDns = string.Empty;

            if (_selectedAdapter != null)
            {
                if (_selectedAdapter.Gateways != null)
                {
                    foreach (string gw in _selectedAdapter.Gateways)
                    {
                        string clean = StripCidrSuffix(gw);
                        if (!string.IsNullOrEmpty(clean) && seenTargets.Add(clean))
                        {
                            targetCandidates.Add(clean);
                            if (string.IsNullOrEmpty(primaryGw))
                            {
                                primaryGw = clean;
                            }
                        }
                    }
                }
                if (_selectedAdapter.DnsServers != null)
                {
                    foreach (string dns in _selectedAdapter.DnsServers)
                    {
                        string clean = StripCidrSuffix(dns);
                        if (!string.IsNullOrEmpty(clean) && seenTargets.Add(clean))
                        {
                            targetCandidates.Add(clean);
                            if (string.IsNullOrEmpty(primaryDns))
                            {
                                primaryDns = clean;
                            }
                        }
                    }
                }
            }

            string[] commonTargets = new string[] { "8.8.8.8", "1.1.1.1", "google.com", "127.0.0.1" };
            for (int i = 0; i < commonTargets.Length; i++)
            {
                if (seenTargets.Add(commonTargets[i]))
                {
                    targetCandidates.Add(commonTargets[i]);
                }
            }

            _targetCombo.Items.Clear();
            foreach (string t in targetCandidates)
            {
                _targetCombo.Items.Add(t);
            }

            if (!string.IsNullOrEmpty(primaryGw))
            {
                _targetCombo.Text = primaryGw;
            }
            else if (!string.IsNullOrEmpty(primaryDns))
            {
                _targetCombo.Text = primaryDns;
            }
            else
            {
                _targetCombo.Text = "8.8.8.8";
            }

            if (!string.IsNullOrEmpty(primaryGw))
            {
                _presetGwButton.Enabled = true;
                _toolTip.SetToolTip(_presetGwButton, primaryGw);
                string gwCapture = primaryGw;
                _presetGwButton.Click += delegate { _targetCombo.Text = gwCapture; };
            }
            else
            {
                _presetGwButton.Enabled = false;
                _toolTip.SetToolTip(_presetGwButton, "選択中のインターフェースにデフォルト GW がありません");
            }

            if (!string.IsNullOrEmpty(primaryDns))
            {
                _presetDnsButton.Enabled = true;
                _toolTip.SetToolTip(_presetDnsButton, primaryDns);
                string dnsCapture = primaryDns;
                _presetDnsButton.Click += delegate { _targetCombo.Text = dnsCapture; };
            }
            else
            {
                _presetDnsButton.Enabled = false;
                _toolTip.SetToolTip(_presetDnsButton, "選択中のインターフェースに DNS サーバーがありません");
            }

            // Populate Source IPs (-S)
            _sourceCombo.Items.Clear();
            _sourceCombo.Items.Add(new PingSourceOption(string.Empty, "(自動 / ルーティングテーブルに従う)", false));

            HashSet<string> seenSourceIps = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            if (_selectedAdapter != null)
            {
                AddAdapterSourceOptions(_selectedAdapter, true, seenSourceIps);
            }

            foreach (AdapterInfo adapter in _allAdapters)
            {
                if (adapter == null || !adapter.IsUp || adapter.IsLoopbackOrTunnel)
                {
                    continue;
                }
                if (_selectedAdapter != null && string.Equals(adapter.Id, _selectedAdapter.Id, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
                AddAdapterSourceOptions(adapter, false, seenSourceIps);
            }

            _sourceCombo.SelectedIndex = 0;
        }

        private void AddAdapterSourceOptions(AdapterInfo adapter, bool isSelected, HashSet<string> seenIps)
        {
            string prefix = isSelected ? "★ " : string.Empty;
            string adapterLabel = isSelected
                ? string.Format("[選択中: {0}]", adapter.Name)
                : string.Format("[{0}]", adapter.Name);

            if (adapter.IPv4Addresses != null)
            {
                foreach (string raw in adapter.IPv4Addresses)
                {
                    string ip = StripCidrSuffix(raw);
                    if (!string.IsNullOrEmpty(ip) && seenIps.Add(ip))
                    {
                        _sourceCombo.Items.Add(new PingSourceOption(
                            ip,
                            string.Format("{0}{1}  {2}", prefix, ip, adapterLabel),
                            false));
                    }
                }
            }

            if (adapter.IPv6Addresses != null)
            {
                foreach (string raw in adapter.IPv6Addresses)
                {
                    string ip = StripCidrSuffix(raw);
                    if (string.IsNullOrEmpty(ip))
                    {
                        continue;
                    }
                    if (ip.StartsWith("fe80:", StringComparison.OrdinalIgnoreCase) &&
                        ip.IndexOf('%') < 0 &&
                        adapter.InterfaceIndex.HasValue)
                    {
                        ip = string.Format("{0}%{1}", ip, adapter.InterfaceIndex.Value);
                    }
                    if (seenIps.Add(ip))
                    {
                        _sourceCombo.Items.Add(new PingSourceOption(
                            ip,
                            string.Format("{0}{1}  {2}", prefix, ip, adapterLabel),
                            true));
                    }
                }
            }
        }

        private PingSourceOption GetSelectedSourceOption()
        {
            return _sourceCombo.SelectedItem as PingSourceOption;
        }

        private void UpdateDontFragmentAvailability()
        {
            PingSourceOption src = GetSelectedSourceOption();
            int ipMode = _ipVersionCombo.SelectedIndex;
            bool ipv6Active = (ipMode == 2) || (ipMode == 0 && src != null && !string.IsNullOrEmpty(src.IpAddress) && src.IsIPv6);
            _dontFragmentCheck.Enabled = !_isRunning && !ipv6Active;
            if (ipv6Active && _dontFragmentCheck.Checked)
            {
                _dontFragmentCheck.Checked = false;
            }
        }

        private void UpdateUiState()
        {
            bool idle = !_isRunning;
            _targetCombo.Enabled = idle;
            _presetGwButton.Enabled = idle && !string.IsNullOrEmpty(_toolTip.GetToolTip(_presetGwButton)) && _selectedAdapter != null && _selectedAdapter.Gateways != null && _selectedAdapter.Gateways.Count > 0;
            _presetDnsButton.Enabled = idle && !string.IsNullOrEmpty(_toolTip.GetToolTip(_presetDnsButton)) && _selectedAdapter != null && _selectedAdapter.DnsServers != null && _selectedAdapter.DnsServers.Count > 0;
            _presetGoogleDnsButton.Enabled = idle;
            _presetCloudflareDnsButton.Enabled = idle;
            _presetGoogleHostButton.Enabled = idle;
            _sourceCombo.Enabled = idle;
            _continuousCheck.Enabled = idle;
            _countUpDown.Enabled = idle && !_continuousCheck.Checked;
            _timeoutUpDown.Enabled = idle;
            _sizeUpDown.Enabled = idle;
            _ipVersionCombo.Enabled = idle;
            UpdateDontFragmentAvailability();

            _startButton.Enabled = idle;
            _stopButton.Enabled = _isRunning;
            _clearButton.Enabled = idle;
            this.AcceptButton = idle ? (IButtonControl)_startButton : null;
        }

        private void ResetStats()
        {
            _sentCount = 0;
            _receivedCount = 0;
            _lostCount = 0;
            _minRtt = 0;
            _maxRtt = 0;
            _sumRtt = 0;
            _hasRtt = false;
            SetBadge("待機中", Color.FromArgb(100, 116, 139));
            UpdateStatsLabel();
        }

        private void SetBadge(string text, Color foreColor)
        {
            _statusBadge.Text = text;
            _statusBadge.ForeColor = foreColor;
        }

        private void UpdateStatsLabel()
        {
            if (_sentCount == 0)
            {
                _statsLabel.Text = "送信: 0  受信: 0  損失: 0 (0%)  RTT: -";
                return;
            }

            int lossPct = (int)Math.Round((_lostCount * 100.0) / _sentCount);
            string rttPart = "-";
            if (_hasRtt && _receivedCount > 0)
            {
                long avg = _sumRtt / _receivedCount;
                rttPart = string.Format("最小 {0}ms / 平均 {1}ms / 最大 {2}ms", _minRtt, avg, _maxRtt);
            }

            _statsLabel.Text = string.Format(
                "送信: {0}  受信: {1}  損失: {2} ({3}%)  RTT: {4}",
                _sentCount,
                _receivedCount,
                _lostCount,
                lossPct,
                rttPart);
        }

        private void StartPing()
        {
            if (_isRunning)
            {
                return;
            }

            string target;
            string err;
            if (!TryValidateTarget(_targetCombo.Text, out target, out err))
            {
                MessageBox.Show(this, err, "入力エラー", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                _targetCombo.Focus();
                return;
            }

            PingSourceOption src = GetSelectedSourceOption();
            string sourceIp = src != null ? src.IpAddress : string.Empty;
            bool sourceIsIPv6 = src != null && src.IsIPv6;
            int ipMode = _ipVersionCombo.SelectedIndex;

            // Validate IP family mismatch when user forces -4/-6 against selected source IP
            if (!string.IsNullOrEmpty(sourceIp))
            {
                if (ipMode == 1 && sourceIsIPv6)
                {
                    MessageBox.Show(this, "送信元 IP に IPv6 アドレスが選択されているため、IPv4 (-4) と併用できません。", "設定エラー", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    return;
                }
                if (ipMode == 2 && !sourceIsIPv6)
                {
                    MessageBox.Show(this, "送信元 IP に IPv4 アドレスが選択されているため、IPv6 (-6) と併用できません。", "設定エラー", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    return;
                }

                IPAddress parsedTarget;
                if (IPAddress.TryParse(target.Split('%')[0], out parsedTarget))
                {
                    bool targetIsV6 = parsedTarget.AddressFamily == AddressFamily.InterNetworkV6;
                    if (targetIsV6 != sourceIsIPv6)
                    {
                        MessageBox.Show(this, "送信先 IP と送信元 IP (-S) のアドレスファミリ (IPv4 / IPv6) が一致していません。", "設定エラー", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                        return;
                    }
                }
            }

            string args = BuildPingArguments(
                target,
                _continuousCheck.Checked,
                (int)_countUpDown.Value,
                (int)_timeoutUpDown.Value,
                (int)_sizeUpDown.Value,
                _dontFragmentCheck.Checked,
                ipMode,
                sourceIp,
                sourceIsIPv6);

            _sentCount = 0;
            _receivedCount = 0;
            _lostCount = 0;
            _minRtt = 0;
            _maxRtt = 0;
            _sumRtt = 0;
            _hasRtt = false;
            _stopRequested = false;
            _activeTarget = target;
            _isRunning = true;

            SetBadge("実行中...", Color.FromArgb(37, 99, 235));
            UpdateStatsLabel();
            UpdateUiState();

            if (_outputBox.TextLength > 0)
            {
                AppendOutputLine(string.Empty);
            }
            AppendOutputLine(string.Format("[{0}] > ping.exe {1}", DateTime.Now.ToString("HH:mm:ss"), args));

            try
            {
                ProcessStartInfo psi = new ProcessStartInfo();
                psi.FileName = "ping.exe";
                psi.Arguments = args;
                psi.UseShellExecute = false;
                psi.RedirectStandardOutput = true;
                psi.RedirectStandardError = true;
                psi.CreateNoWindow = true;
                psi.StandardOutputEncoding = Encoding.Default;
                psi.StandardErrorEncoding = Encoding.Default;

                Process proc = new Process();
                proc.StartInfo = psi;
                proc.EnableRaisingEvents = true;

                proc.OutputDataReceived += delegate(object sender, DataReceivedEventArgs e)
                {
                    if (e.Data != null)
                    {
                        HandlePingOutputLine(e.Data);
                    }
                };
                proc.ErrorDataReceived += delegate(object sender, DataReceivedEventArgs e)
                {
                    if (e.Data != null)
                    {
                        HandlePingOutputLine("[stderr] " + e.Data);
                    }
                };
                proc.Exited += delegate
                {
                    ThreadPool.QueueUserWorkItem(delegate
                    {
                        try
                        {
                            // Wait for async stdout/stderr callbacks to finish flushing
                            proc.WaitForExit();
                        }
                        catch
                        {
                        }
                        SafeUiInvoke(delegate
                        {
                            FinishPingUi(proc);
                        });
                    });
                };

                lock (_procLock)
                {
                    _pingProcess = proc;
                }

                proc.Start();
                proc.BeginOutputReadLine();
                proc.BeginErrorReadLine();
            }
            catch (Exception ex)
            {
                lock (_procLock)
                {
                    _pingProcess = null;
                }
                _isRunning = false;
                AppendOutputLine(string.Format("[エラー] ping.exe の起動に失敗しました: {0}", ex.Message));
                SetBadge("エラー", Color.FromArgb(185, 28, 28));
                UpdateUiState();
            }
        }

        private void HandlePingOutputLine(string line)
        {
            SafeUiInvoke(delegate
            {
                AppendOutputLine(line);
                int rtt;
                PingLineKind kind = ParsePingOutputLine(line, out rtt);
                if (kind == PingLineKind.Reply)
                {
                    _sentCount++;
                    _receivedCount++;
                    if (rtt >= 0)
                    {
                        if (!_hasRtt)
                        {
                            _minRtt = rtt;
                            _maxRtt = rtt;
                            _hasRtt = true;
                        }
                        else
                        {
                            if (rtt < _minRtt) _minRtt = rtt;
                            if (rtt > _maxRtt) _maxRtt = rtt;
                        }
                        _sumRtt += rtt;
                    }
                    UpdateStatsLabel();
                }
                else if (kind == PingLineKind.TimeoutOrError)
                {
                    _sentCount++;
                    _lostCount++;
                    UpdateStatsLabel();
                }
            });
        }

        private void FinishPingUi(Process proc)
        {
            lock (_procLock)
            {
                if (_pingProcess == proc)
                {
                    _pingProcess = null;
                }
            }
            try
            {
                proc.Dispose();
            }
            catch
            {
            }

            if (!_isRunning)
            {
                return;
            }
            _isRunning = false;

            if (_stopRequested)
            {
                AppendOutputLine("--- ユーザーにより中断されました ---");
                AppendOutputLine(_statsLabel.Text);
                SetBadge("停止", Color.FromArgb(180, 83, 9));
            }
            else if (_receivedCount > 0)
            {
                SetBadge("完了 (応答あり)", Color.FromArgb(21, 128, 61));
            }
            else
            {
                SetBadge("完了 (応答なし)", Color.FromArgb(185, 28, 28));
            }

            UpdateUiState();

            if (_onLog != null)
            {
                string stateWord = _stopRequested ? "中断" : "完了";
                _onLog(string.Format("Ping 試験{0} ({1}): {2}", stateWord, _activeTarget, _statsLabel.Text));
            }
        }

        private void StopPing()
        {
            Process toKill = null;
            lock (_procLock)
            {
                if (_pingProcess != null)
                {
                    _stopRequested = true;
                    toKill = _pingProcess;
                }
            }

            if (toKill != null)
            {
                try
                {
                    if (!toKill.HasExited)
                    {
                        toKill.Kill();
                    }
                }
                catch
                {
                }
            }
        }

        private void ClearOutput()
        {
            if (_isRunning)
            {
                return;
            }
            _outputBox.Clear();
            ResetStats();
        }

        private void CopyOutput()
        {
            if (!string.IsNullOrEmpty(_outputBox.Text))
            {
                Clipboard.SetText(_outputBox.Text);
            }
        }

        private void AppendOutputLine(string line)
        {
            if (_outputBox.TextLength > 0)
            {
                _outputBox.AppendText(Environment.NewLine);
            }
            _outputBox.AppendText(line);
        }

        private void SafeUiInvoke(MethodInvoker action)
        {
            if (this.IsDisposed || !this.IsHandleCreated)
            {
                return;
            }
            try
            {
                if (this.InvokeRequired)
                {
                    this.BeginInvoke(action);
                }
                else
                {
                    action();
                }
            }
            catch
            {
            }
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            StopPing();
            base.OnFormClosing(e);
        }

        public static bool RunSelfTest(out string report)
        {
            StringBuilder sb = new StringBuilder();
            bool ok = true;

            // 1. Validate target checks
            string validated;
            string err;
            if (!TryValidateTarget(" 192.168.1.1 ", out validated, out err) || validated != "192.168.1.1")
            {
                ok = false;
                sb.AppendLine("FAIL: TryValidateTarget failed on valid IPv4.");
            }
            if (!TryValidateTarget("fe80::1%12", out validated, out err) || validated != "fe80::1%12")
            {
                ok = false;
                sb.AppendLine("FAIL: TryValidateTarget failed on IPv6 with zone ID.");
            }
            if (!TryValidateTarget("dns.google", out validated, out err) || validated != "dns.google")
            {
                ok = false;
                sb.AppendLine("FAIL: TryValidateTarget failed on hostname.");
            }
            if (TryValidateTarget("", out validated, out err) ||
                TryValidateTarget("-t", out validated, out err) ||
                TryValidateTarget("8.8.8.8 & calc", out validated, out err))
            {
                ok = false;
                sb.AppendLine("FAIL: TryValidateTarget failed to reject unsafe/empty input.");
            }
            else
            {
                sb.AppendLine("PASS: Target validation and injection guard verified.");
            }

            // 2. Argument builder checks
            string arg1 = BuildPingArguments("8.8.8.8", false, 4, 1000, 32, false, 0, string.Empty, false);
            if (arg1 != "-n 4 -w 1000 -l 32 8.8.8.8")
            {
                ok = false;
                sb.AppendLine("FAIL: Default ping args mismatch: " + arg1);
            }
            string arg2 = BuildPingArguments("172.17.3.254", true, 4, 2000, 1472, true, 0, "172.17.1.5", false);
            if (arg2 != "-4 -S 172.17.1.5 -t -w 2000 -l 1472 -f 172.17.3.254")
            {
                ok = false;
                sb.AppendLine("FAIL: Continuous/DF/Source IPv4 ping args mismatch: " + arg2);
            }
            string arg3 = BuildPingArguments("2001:4860:4860::8888", false, 2, 1000, 32, true, 0, "fe80::1%5", true);
            if (arg3 != "-6 -S fe80::1%5 -n 2 -w 1000 -l 32 2001:4860:4860::8888")
            {
                ok = false;
                sb.AppendLine("FAIL: IPv6 ping args (suppressing -f) mismatch: " + arg3);
            }
            if (ok)
            {
                sb.AppendLine("PASS: BuildPingArguments verified (default, continuous/-f/-S IPv4, IPv6).");
            }

            // 3. Output line parser checks (EN & JA)
            int rtt;
            if (ParsePingOutputLine("Reply from 127.0.0.1: bytes=32 time<1ms TTL=128", out rtt) != PingLineKind.Reply || rtt != 0)
            {
                ok = false;
                sb.AppendLine("FAIL: ParsePingOutputLine failed for English time<1ms.");
            }
            if (ParsePingOutputLine("Reply from 8.8.8.8: bytes=32 time=14ms TTL=117", out rtt) != PingLineKind.Reply || rtt != 14)
            {
                ok = false;
                sb.AppendLine("FAIL: ParsePingOutputLine failed for English time=14ms.");
            }
            if (ParsePingOutputLine("127.0.0.1 からの応答: バイト数 =32 時間 <1ms TTL=128", out rtt) != PingLineKind.Reply || rtt != 0)
            {
                ok = false;
                sb.AppendLine("FAIL: ParsePingOutputLine failed for Japanese 時間 <1ms.");
            }
            if (ParsePingOutputLine("8.8.8.8 からの応答: バイト数 =32 時間 =23ms TTL=117", out rtt) != PingLineKind.Reply || rtt != 23)
            {
                ok = false;
                sb.AppendLine("FAIL: ParsePingOutputLine failed for Japanese 時間 =23ms.");
            }
            if (ParsePingOutputLine("Request timed out.", out rtt) != PingLineKind.TimeoutOrError ||
                ParsePingOutputLine("要求がタイムアウトしました。", out rtt) != PingLineKind.TimeoutOrError)
            {
                ok = false;
                sb.AppendLine("FAIL: ParsePingOutputLine failed for timeout lines.");
            }
            else
            {
                sb.AppendLine("PASS: English/Japanese ping output parser verified.");
            }

            // 4. Synthetic UI smoke test for PingDialog
            AdapterInfo synth = new AdapterInfo();
            synth.Id = "{TEST-GUID}";
            synth.Name = "Wi-Fi Test";
            synth.IsUp = true;
            synth.InterfaceIndex = 12;
            synth.IPv4Addresses.Add("192.168.10.5/24");
            synth.IPv6Addresses.Add("fe80::1234/64");
            synth.Gateways.Add("192.168.10.1");
            synth.DnsServers.Add("192.168.10.2");

            using (PingDialog dlg = new PingDialog(synth, new List<AdapterInfo> { synth }, null))
            {
                dlg.ShowInTaskbar = false;
                dlg.Opacity = 0;
                dlg.StartPosition = FormStartPosition.Manual;
                dlg.Location = new Point(-32000, -32000);
                dlg.Show();
                Application.DoEvents();

                if (dlg._targetCombo.Text != "192.168.10.1")
                {
                    ok = false;
                    sb.AppendLine("FAIL: PingDialog default target expected '192.168.10.1', got '" + dlg._targetCombo.Text + "'.");
                }
                bool foundStrippedSource = false;
                foreach (object item in dlg._sourceCombo.Items)
                {
                    PingSourceOption opt = item as PingSourceOption;
                    if (opt != null && opt.IpAddress == "192.168.10.5")
                    {
                        foundStrippedSource = true;
                        break;
                    }
                }
                if (!foundStrippedSource)
                {
                    ok = false;
                    sb.AppendLine("FAIL: PingDialog source combo missing CIDR-stripped IP '192.168.10.5'.");
                }
                else
                {
                    sb.AppendLine("PASS: PingDialog offscreen initialization, GW preset, and source IP population verified.");
                }
                dlg.Close();
            }

            report = sb.ToString();
            return ok;
        }
    }
}
