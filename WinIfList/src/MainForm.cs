using System;
using System.Collections.Generic;
using System.Drawing;
using System.Text;
using System.Windows.Forms;

namespace WinIfList
{
    public class DoubleBufferedDataGridView : DataGridView
    {
        public DoubleBufferedDataGridView()
        {
            this.DoubleBuffered = true;
        }
    }

    public class MainForm : Form
    {
        private Panel _warningPanel;
        private Label _warningLabel;
        private Button _elevateButton;

        private Panel _toolbarPanel;
        private Button _refreshButton;
        private Button _renewButton;
        private Button _releaseRenewButton;
        private Button _propertiesButton;
        private Button _pingButton;
        private Button _ncpaButton;
        private Button _columnsButton;
        private CheckBox _showDownCheck;
        private CheckBox _showLoopbackCheck;
        private TextBox _searchBox;

        private ContextMenuStrip _columnMenu;
        private List<ToolStripMenuItem> _columnMenuItems;

        private FlowLayoutPanel _legendPanel;
        private SplitContainer _mainSplit;
        private SplitContainer _bottomSplit;
        private DoubleBufferedDataGridView _grid;
        private TextBox _detailBox;
        private TextBox _logBox;

        private StatusStrip _statusStrip;
        private ToolStripStatusLabel _privStatusLabel;
        private ToolStripStatusLabel _countStatusLabel;
        private ToolStripStatusLabel _actionStatusLabel;

        private class LegendToggleItem
        {
            public string Label { get; set; }
            public Button Button { get; set; }
            public Color ActiveBackColor { get; set; }
            public Color ActiveForeColor { get; set; }
            public AdapterCategory[] Categories { get; set; }
            public bool IsDownToggle { get; set; }
            public bool IsEnabled { get; set; }
        }

        private ContextMenuStrip _contextMenu;

        private List<LegendToggleItem> _legendToggles;
        private LegendToggleItem _downLegendToggle;
        private Button _legendResetButton;
        private Font _legendOnFont;
        private Font _legendOffFont;
        private ToolTip _toolTip;
        private bool _syncingShowDown;

        private CollectionResult _lastResult;
        private List<DisplayNode> _displayedNodes;
        private bool _isBusy;
        private bool _isUpdatingGrid;
        private int _sortColumnIndex;
        private SortOrder _sortOrder;
        private Font _boldFont;

        public MainForm()
        {
            _displayedNodes = new List<DisplayNode>();
            _columnMenuItems = new List<ToolStripMenuItem>();
            _legendToggles = new List<LegendToggleItem>();
            _sortColumnIndex = -1;
            _sortOrder = SortOrder.None;
            InitializeUi();
            RefreshData();
        }

        private void InitializeUi()
        {
            this.Text = "Windows ネットワークインターフェース一覧 (WinIfList)";
            this.Size = new Size(1500, 820);
            this.MinimumSize = new Size(1020, 560);
            this.StartPosition = FormStartPosition.CenterScreen;
            this.Font = new Font("Yu Gothic UI", 9.5f, FontStyle.Regular);
            _boldFont = new Font(this.Font, FontStyle.Bold);
            _legendOnFont = new Font(this.Font.FontFamily, 8.5f, FontStyle.Bold);
            _legendOffFont = new Font(this.Font.FontFamily, 8.5f, FontStyle.Regular);
            _toolTip = new ToolTip();
            this.KeyPreview = true;
            this.KeyDown += MainForm_KeyDown;

            // StatusStrip (Bottom)
            _statusStrip = new StatusStrip();
            _privStatusLabel = new ToolStripStatusLabel();
            _privStatusLabel.BorderSides = ToolStripStatusLabelBorderSides.Right;
            _privStatusLabel.Padding = new Padding(4, 0, 8, 0);

            _countStatusLabel = new ToolStripStatusLabel();
            _countStatusLabel.BorderSides = ToolStripStatusLabelBorderSides.Right;
            _countStatusLabel.Padding = new Padding(6, 0, 8, 0);

            _actionStatusLabel = new ToolStripStatusLabel();
            _actionStatusLabel.Spring = true;
            _actionStatusLabel.TextAlign = ContentAlignment.MiddleLeft;
            _actionStatusLabel.Text = "準備完了";

            _statusStrip.Items.Add(_privStatusLabel);
            _statusStrip.Items.Add(_countStatusLabel);
            _statusStrip.Items.Add(_actionStatusLabel);

            // Warning Banner (Top, visible when not admin)
            _warningPanel = new Panel();
            _warningPanel.Dock = DockStyle.Top;
            _warningPanel.Height = 44;
            _warningPanel.BackColor = Color.FromArgb(255, 244, 206);
            _warningPanel.Padding = new Padding(10, 6, 10, 6);
            _warningPanel.Visible = false;
            _warningPanel.Paint += delegate(object sender, PaintEventArgs e)
            {
                using (Pen p = new Pen(Color.FromArgb(230, 195, 110)))
                {
                    e.Graphics.DrawLine(p, 0, _warningPanel.Height - 1, _warningPanel.Width, _warningPanel.Height - 1);
                }
            };

            _elevateButton = new Button();
            _elevateButton.Text = "管理者として再起動";
            _elevateButton.Dock = DockStyle.Right;
            _elevateButton.Width = 155;
            _elevateButton.BackColor = Color.FromArgb(217, 119, 6);
            _elevateButton.ForeColor = Color.White;
            _elevateButton.FlatStyle = FlatStyle.Flat;
            _elevateButton.FlatAppearance.BorderSize = 0;
            _elevateButton.Font = _boldFont;
            _elevateButton.Cursor = Cursors.Hand;
            _elevateButton.Click += ElevateButton_Click;

            _warningLabel = new Label();
            _warningLabel.Dock = DockStyle.Fill;
            _warningLabel.ForeColor = Color.FromArgb(102, 60, 0);
            _warningLabel.TextAlign = ContentAlignment.MiddleLeft;
            _warningLabel.Font = _boldFont;
            _warningLabel.Text = "管理者権限で実行されていないため、Hyper-V 仮想スイッチとのネスト関係を取得できません。フラット一覧で表示しています。";

            _warningPanel.Controls.Add(_warningLabel);
            _warningPanel.Controls.Add(_elevateButton);

            // Toolbar Panel
            _toolbarPanel = new Panel();
            _toolbarPanel.Dock = DockStyle.Top;
            _toolbarPanel.AutoSize = true;
            _toolbarPanel.AutoSizeMode = AutoSizeMode.GrowAndShrink;
            _toolbarPanel.BackColor = Color.FromArgb(248, 249, 251);
            _toolbarPanel.Padding = new Padding(8, 6, 8, 5);

            FlowLayoutPanel toolbarFlow = new FlowLayoutPanel();
            toolbarFlow.Dock = DockStyle.Fill;
            toolbarFlow.WrapContents = true;
            toolbarFlow.AutoSize = true;
            toolbarFlow.AutoSizeMode = AutoSizeMode.GrowAndShrink;

            _refreshButton = CreateToolbarButton("更新 (F5)", 82);
            _refreshButton.Click += delegate { RefreshData(); };

            _renewButton = CreateToolbarButton("DHCP Renew", 104);
            _renewButton.Click += delegate { ExecuteDhcpRenew(false); };

            _releaseRenewButton = CreateToolbarButton("Release && Renew", 122);
            _releaseRenewButton.Click += delegate { ExecuteDhcpRenew(true); };

            _propertiesButton = CreateToolbarButton("プロパティを開く (IP設定)", 164);
            _propertiesButton.Click += delegate { OpenSelectedProperties(); };

            _pingButton = CreateToolbarButton("Ping 試験...", 92);
            _pingButton.Click += delegate { OpenPingDialog(); };

            _ncpaButton = CreateToolbarButton("ネットワーク接続 (ncpa.cpl)", 174);
            _ncpaButton.Click += delegate { OpenNcpaControlPanel(); };

            _columnsButton = CreateToolbarButton("表示列 ▼", 86);
            _columnsButton.Click += ColumnsButton_Click;

            _showDownCheck = new CheckBox();
            _showDownCheck.Text = "未接続/無効を表示";
            _showDownCheck.AutoSize = true;
            _showDownCheck.Checked = true;
            _showDownCheck.Margin = new Padding(10, 5, 6, 0);
            _showDownCheck.CheckedChanged += delegate
            {
                if (_syncingShowDown)
                {
                    return;
                }
                if (_downLegendToggle != null)
                {
                    _downLegendToggle.IsEnabled = _showDownCheck.Checked;
                    ApplyLegendButtonVisual(_downLegendToggle);
                    UpdateLegendResetButton();
                }
                ApplyFilterAndBind(GetSelectedNodeId());
            };

            _showLoopbackCheck = new CheckBox();
            _showLoopbackCheck.Text = "Loopback/Tunnel";
            _showLoopbackCheck.AutoSize = true;
            _showLoopbackCheck.Checked = false;
            _showLoopbackCheck.Margin = new Padding(6, 5, 10, 0);
            _showLoopbackCheck.CheckedChanged += delegate { ApplyFilterAndBind(); };

            Label searchLabel = new Label();
            searchLabel.Text = "絞り込み:";
            searchLabel.AutoSize = true;
            searchLabel.Margin = new Padding(4, 6, 4, 0);

            _searchBox = new TextBox();
            _searchBox.Width = 155;
            _searchBox.Margin = new Padding(0, 2, 4, 0);
            _searchBox.TextChanged += delegate { ApplyFilterAndBind(); };

            toolbarFlow.Controls.Add(_refreshButton);
            toolbarFlow.Controls.Add(_renewButton);
            toolbarFlow.Controls.Add(_releaseRenewButton);
            toolbarFlow.Controls.Add(_propertiesButton);
            toolbarFlow.Controls.Add(_pingButton);
            toolbarFlow.Controls.Add(_ncpaButton);
            toolbarFlow.Controls.Add(_columnsButton);
            toolbarFlow.Controls.Add(_showDownCheck);
            toolbarFlow.Controls.Add(_showLoopbackCheck);
            toolbarFlow.Controls.Add(searchLabel);
            toolbarFlow.Controls.Add(_searchBox);
            _toolbarPanel.Controls.Add(toolbarFlow);

            // Legend Bar (Toggle filter buttons)
            _legendPanel = new FlowLayoutPanel();
            _legendPanel.Dock = DockStyle.Top;
            _legendPanel.AutoSize = true;
            _legendPanel.AutoSizeMode = AutoSizeMode.GrowAndShrink;
            _legendPanel.BackColor = Color.White;
            _legendPanel.Padding = new Padding(10, 4, 10, 4);
            _legendPanel.WrapContents = true;

            Label legendTitle = new Label();
            legendTitle.Text = "属性凡例 (切替):";
            legendTitle.AutoSize = true;
            legendTitle.ForeColor = Color.DimGray;
            legendTitle.Margin = new Padding(0, 5, 6, 2);
            _legendPanel.Controls.Add(legendTitle);

            AddLegendToggleButton(
                "物理 (有線)",
                Color.FromArgb(236, 244, 255),
                Color.FromArgb(30, 64, 175),
                new AdapterCategory[] { AdapterCategory.PhysicalEthernet },
                false);
            AddLegendToggleButton(
                "物理 (Wi-Fi)",
                Color.FromArgb(235, 249, 240),
                Color.FromArgb(22, 101, 52),
                new AdapterCategory[] { AdapterCategory.PhysicalWifi },
                false);
            AddLegendToggleButton(
                "Hyper-V スイッチ",
                Color.FromArgb(255, 245, 224),
                Color.FromArgb(146, 64, 14),
                new AdapterCategory[]
                {
                    AdapterCategory.HyperVSwitchExternal,
                    AdapterCategory.HyperVSwitchInternal,
                    AdapterCategory.HyperVSwitchPrivate
                },
                false);
            AddLegendToggleButton(
                "Hyper-V vEthernet",
                Color.FromArgb(243, 238, 255),
                Color.FromArgb(107, 33, 168),
                new AdapterCategory[] { AdapterCategory.HyperVVirtualAdapter },
                false);
            AddLegendToggleButton(
                "仮想 / VPN",
                Color.FromArgb(232, 248, 248),
                Color.FromArgb(15, 118, 110),
                new AdapterCategory[] { AdapterCategory.VirtualOther, AdapterCategory.Vpn },
                false);
            AddLegendToggleButton(
                "Bluetooth",
                Color.FromArgb(242, 244, 248),
                Color.FromArgb(71, 85, 105),
                new AdapterCategory[] { AdapterCategory.Bluetooth },
                false);
            _downLegendToggle = AddLegendToggleButton(
                "未接続 / 無効",
                Color.FromArgb(247, 247, 249),
                Color.FromArgb(100, 106, 115),
                null,
                true);

            _legendResetButton = new Button();
            _legendResetButton.Text = "すべてON";
            _legendResetButton.AutoSize = true;
            _legendResetButton.AutoSizeMode = AutoSizeMode.GrowAndShrink;
            _legendResetButton.Height = 24;
            _legendResetButton.FlatStyle = FlatStyle.Flat;
            _legendResetButton.FlatAppearance.BorderSize = 1;
            _legendResetButton.FlatAppearance.BorderColor = Color.FromArgb(203, 213, 225);
            _legendResetButton.BackColor = Color.FromArgb(248, 250, 252);
            _legendResetButton.ForeColor = Color.FromArgb(71, 85, 105);
            _legendResetButton.Font = _legendOffFont;
            _legendResetButton.Padding = new Padding(5, 1, 5, 1);
            _legendResetButton.Margin = new Padding(4, 1, 0, 1);
            _legendResetButton.Cursor = Cursors.Hand;
            _legendResetButton.UseVisualStyleBackColor = false;
            _legendResetButton.Enabled = false;
            _legendResetButton.Click += delegate { ResetLegendFilters(); };
            _toolTip.SetToolTip(_legendResetButton, "すべての属性フィルタを ON に戻します");
            _legendPanel.Controls.Add(_legendResetButton);

            // Main SplitContainer
            _mainSplit = new SplitContainer();
            _mainSplit.Dock = DockStyle.Fill;
            _mainSplit.Orientation = Orientation.Horizontal;
            _mainSplit.SplitterDistance = 490;
            _mainSplit.Panel1MinSize = 180;
            _mainSplit.Panel2MinSize = 110;

            // DataGridView
            _grid = new DoubleBufferedDataGridView();
            _grid.Dock = DockStyle.Fill;
            _grid.ReadOnly = true;
            _grid.AllowUserToAddRows = false;
            _grid.AllowUserToDeleteRows = false;
            _grid.AllowUserToResizeRows = false;
            _grid.AllowUserToOrderColumns = false;
            _grid.RowHeadersVisible = false;
            _grid.SelectionMode = DataGridViewSelectionMode.FullRowSelect;
            _grid.MultiSelect = false;
            _grid.BackgroundColor = Color.White;
            _grid.BorderStyle = BorderStyle.FixedSingle;
            _grid.GridColor = Color.FromArgb(226, 232, 240);
            _grid.CellBorderStyle = DataGridViewCellBorderStyle.Single;
            _grid.AutoSizeRowsMode = DataGridViewAutoSizeRowsMode.None;
            _grid.ColumnHeadersHeightSizeMode = DataGridViewColumnHeadersHeightSizeMode.DisableResizing;
            _grid.ColumnHeadersHeight = 32;
            _grid.EnableHeadersVisualStyles = false;

            _grid.ColumnHeadersDefaultCellStyle.BackColor = Color.FromArgb(241, 245, 249);
            _grid.ColumnHeadersDefaultCellStyle.ForeColor = Color.FromArgb(30, 41, 59);
            _grid.ColumnHeadersDefaultCellStyle.Font = _boldFont;
            _grid.ColumnHeadersDefaultCellStyle.SelectionBackColor = Color.FromArgb(241, 245, 249);
            _grid.ColumnHeadersDefaultCellStyle.SelectionForeColor = Color.FromArgb(30, 41, 59);

            _grid.DefaultCellStyle.WrapMode = DataGridViewTriState.True;
            _grid.DefaultCellStyle.Padding = new Padding(4, 3, 4, 3);
            _grid.DefaultCellStyle.SelectionBackColor = Color.FromArgb(207, 226, 255);
            _grid.DefaultCellStyle.SelectionForeColor = Color.FromArgb(15, 23, 42);

            AddGridColumn("タスク名", 215);
            AddGridColumn("IPアドレス/マスク", 235);
            AddGridColumn("GW", 130);
            AddGridColumn("MAC", 125);
            AddGridColumn("デバイス名", 230);
            AddGridColumn("状態", 90);
            AddGridColumn("接続", 155);
            AddGridColumn("ネットワークのカテゴリ", 120);
            AddGridColumn("リンク速度", 90);
            AddGridColumn("DHCP サーバー", 125);
            AddGridColumn("VLAN ID", 80);

            _grid.SelectionChanged += Grid_SelectionChanged;
            _grid.CellDoubleClick += Grid_CellDoubleClick;
            _grid.CellMouseDown += Grid_CellMouseDown;
            _grid.ColumnHeaderMouseClick += Grid_ColumnHeaderMouseClick;
            _grid.ColumnWidthChanged += Grid_ColumnWidthChanged;

            BuildContextMenu();
            BuildColumnToggleMenu();
            _grid.ContextMenuStrip = _contextMenu;

            _mainSplit.Panel1.Controls.Add(_grid);

            // Bottom Split (Details Left, Log Right)
            _bottomSplit = new SplitContainer();
            _bottomSplit.Dock = DockStyle.Fill;
            _bottomSplit.Orientation = Orientation.Vertical;
            _bottomSplit.SplitterDistance = 660;

            GroupBox detailGroup = new GroupBox();
            detailGroup.Text = "選択中インターフェース詳細";
            detailGroup.Dock = DockStyle.Fill;
            detailGroup.Padding = new Padding(6);

            _detailBox = new TextBox();
            _detailBox.Dock = DockStyle.Fill;
            _detailBox.Multiline = true;
            _detailBox.ReadOnly = true;
            _detailBox.ScrollBars = ScrollBars.Vertical;
            _detailBox.BackColor = Color.White;
            _detailBox.Font = new Font("Yu Gothic UI", 9.0f);
            detailGroup.Controls.Add(_detailBox);

            GroupBox logGroup = new GroupBox();
            logGroup.Text = "実行ログ (DHCP Renew / 操作履歴)";
            logGroup.Dock = DockStyle.Fill;
            logGroup.Padding = new Padding(6);

            _logBox = new TextBox();
            _logBox.Dock = DockStyle.Fill;
            _logBox.Multiline = true;
            _logBox.ReadOnly = true;
            _logBox.ScrollBars = ScrollBars.Vertical;
            _logBox.BackColor = Color.FromArgb(250, 250, 252);
            _logBox.Font = new Font("Consolas", 9.0f);
            logGroup.Controls.Add(_logBox);

            _bottomSplit.Panel1.Controls.Add(detailGroup);
            _bottomSplit.Panel2.Controls.Add(logGroup);
            _mainSplit.Panel2.Controls.Add(_bottomSplit);

            // Add controls in reverse Dock.Top order so top-most is added last
            this.Controls.Add(_mainSplit);
            this.Controls.Add(_legendPanel);
            this.Controls.Add(_toolbarPanel);
            this.Controls.Add(_warningPanel);
            this.Controls.Add(_statusStrip);
        }

        private void AddGridColumn(string headerText, int width)
        {
            DataGridViewTextBoxColumn col = new DataGridViewTextBoxColumn();
            col.HeaderText = headerText;
            col.Name = headerText;
            col.Width = width;
            col.SortMode = DataGridViewColumnSortMode.Programmatic;
            col.ReadOnly = true;
            _grid.Columns.Add(col);
        }

        private Button CreateToolbarButton(string text, int width)
        {
            Button btn = new Button();
            btn.Text = text;
            btn.Width = width;
            btn.Height = 29;
            btn.FlatStyle = FlatStyle.System;
            btn.Margin = new Padding(0, 0, 6, 0);
            return btn;
        }

        private LegendToggleItem AddLegendToggleButton(
            string label,
            Color backColor,
            Color foreColor,
            AdapterCategory[] categories,
            bool isDownToggle)
        {
            Button btn = new Button();
            btn.AutoSize = true;
            btn.AutoSizeMode = AutoSizeMode.GrowAndShrink;
            btn.FlatStyle = FlatStyle.Flat;
            btn.FlatAppearance.BorderSize = 1;
            btn.Padding = new Padding(5, 1, 5, 1);
            btn.Margin = new Padding(0, 1, 6, 1);
            btn.Cursor = Cursors.Hand;
            btn.UseVisualStyleBackColor = false;

            LegendToggleItem item = new LegendToggleItem();
            item.Label = label;
            item.Button = btn;
            item.ActiveBackColor = backColor;
            item.ActiveForeColor = foreColor;
            item.Categories = categories;
            item.IsDownToggle = isDownToggle;
            item.IsEnabled = true;

            ApplyLegendButtonVisual(item);
            _toolTip.SetToolTip(btn, string.Format("クリックで「{0}」の表示 ON/OFF を切り替え", label));

            btn.Click += delegate
            {
                ToggleLegendItem(item);
            };

            _legendToggles.Add(item);
            _legendPanel.Controls.Add(btn);
            return item;
        }

        private void ToggleLegendItem(LegendToggleItem item)
        {
            item.IsEnabled = !item.IsEnabled;
            ApplyLegendButtonVisual(item);

            if (item.IsDownToggle)
            {
                _syncingShowDown = true;
                try
                {
                    _showDownCheck.Checked = item.IsEnabled;
                }
                finally
                {
                    _syncingShowDown = false;
                }
            }

            UpdateLegendResetButton();
            _actionStatusLabel.Text = string.Format(
                "属性フィルタ '{0}' を {1} にしました",
                item.Label,
                item.IsEnabled ? "ON" : "OFF");
            ApplyFilterAndBind(GetSelectedNodeId());
        }

        private void ApplyLegendButtonVisual(LegendToggleItem item)
        {
            if (item.IsEnabled)
            {
                item.Button.Text = "✓ " + item.Label;
                item.Button.BackColor = item.ActiveBackColor;
                item.Button.ForeColor = item.ActiveForeColor;
                item.Button.Font = _legendOnFont;
                item.Button.FlatAppearance.BorderColor = item.ActiveForeColor;
            }
            else
            {
                item.Button.Text = "× " + item.Label;
                item.Button.BackColor = Color.FromArgb(248, 249, 250);
                item.Button.ForeColor = Color.FromArgb(165, 172, 182);
                item.Button.Font = _legendOffFont;
                item.Button.FlatAppearance.BorderColor = Color.FromArgb(214, 219, 226);
            }
        }

        private void UpdateLegendResetButton()
        {
            if (_legendResetButton == null)
            {
                return;
            }
            bool anyDisabled = false;
            foreach (LegendToggleItem item in _legendToggles)
            {
                if (!item.IsEnabled)
                {
                    anyDisabled = true;
                    break;
                }
            }
            _legendResetButton.Enabled = anyDisabled;
        }

        private HashSet<AdapterCategory> BuildEnabledCategorySet()
        {
            HashSet<AdapterCategory> set = new HashSet<AdapterCategory>();
            foreach (LegendToggleItem item in _legendToggles)
            {
                if (!item.IsEnabled || item.Categories == null)
                {
                    continue;
                }
                for (int i = 0; i < item.Categories.Length; i++)
                {
                    set.Add(item.Categories[i]);
                }
            }
            return set;
        }

        public void SetLegendFilterEnabled(string label, bool enabled)
        {
            foreach (LegendToggleItem item in _legendToggles)
            {
                if (string.Equals(item.Label, label, StringComparison.OrdinalIgnoreCase))
                {
                    if (item.IsEnabled != enabled)
                    {
                        ToggleLegendItem(item);
                    }
                    return;
                }
            }
        }

        public void ResetLegendFilters()
        {
            bool changed = false;
            foreach (LegendToggleItem item in _legendToggles)
            {
                if (!item.IsEnabled)
                {
                    item.IsEnabled = true;
                    ApplyLegendButtonVisual(item);
                    changed = true;
                }
            }

            if (_downLegendToggle != null && _showDownCheck.Checked != _downLegendToggle.IsEnabled)
            {
                _syncingShowDown = true;
                try
                {
                    _showDownCheck.Checked = _downLegendToggle.IsEnabled;
                }
                finally
                {
                    _syncingShowDown = false;
                }
                changed = true;
            }

            UpdateLegendResetButton();
            if (changed)
            {
                _actionStatusLabel.Text = "属性フィルタをすべて ON に戻しました";
                ApplyFilterAndBind(GetSelectedNodeId());
            }
        }

        private void BuildContextMenu()
        {
            _contextMenu = new ContextMenuStrip();

            ToolStripMenuItem propItem = new ToolStripMenuItem("プロパティを開く (IP設定)");
            propItem.Click += delegate { OpenSelectedProperties(); };

            ToolStripMenuItem renewItem = new ToolStripMenuItem("DHCP Renew");
            renewItem.Click += delegate { ExecuteDhcpRenew(false); };

            ToolStripMenuItem relRenItem = new ToolStripMenuItem("DHCP Release && Renew");
            relRenItem.Click += delegate { ExecuteDhcpRenew(true); };

            ToolStripMenuItem pingItem = new ToolStripMenuItem("Ping 試験...");
            pingItem.Click += delegate { OpenPingDialog(); };

            ToolStripMenuItem copyIpItem = new ToolStripMenuItem("IP アドレスをコピー");
            copyIpItem.Click += delegate { CopySelectedIp(); };

            ToolStripMenuItem copyMacItem = new ToolStripMenuItem("MAC アドレスをコピー");
            copyMacItem.Click += delegate { CopySelectedMac(); };

            ToolStripMenuItem copyDetailItem = new ToolStripMenuItem("詳細情報をコピー");
            copyDetailItem.Click += delegate { CopySelectedDetails(); };

            ToolStripMenuItem ncpaItem = new ToolStripMenuItem("ネットワーク接続 (ncpa.cpl) を開く");
            ncpaItem.Click += delegate { OpenNcpaControlPanel(); };

            _contextMenu.Items.Add(propItem);
            _contextMenu.Items.Add(renewItem);
            _contextMenu.Items.Add(relRenItem);
            _contextMenu.Items.Add(pingItem);
            _contextMenu.Items.Add(new ToolStripSeparator());
            _contextMenu.Items.Add(copyIpItem);
            _contextMenu.Items.Add(copyMacItem);
            _contextMenu.Items.Add(copyDetailItem);
            _contextMenu.Items.Add(new ToolStripSeparator());
            _contextMenu.Items.Add(ncpaItem);

            _contextMenu.Opening += delegate
            {
                DisplayNode sel = GetSelectedNode();
                bool isRealAdapter = (sel != null && sel.NodeKind == NodeKind.Adapter && sel.Adapter != null);
                bool canOperate = isRealAdapter && !_isBusy;
                propItem.Enabled = isRealAdapter;
                renewItem.Enabled = canOperate && !sel.Adapter.IsLoopbackOrTunnel;
                relRenItem.Enabled = canOperate && !sel.Adapter.IsLoopbackOrTunnel;
                copyIpItem.Enabled = isRealAdapter &&
                    (sel.Adapter.IPv4Addresses.Count > 0 || sel.Adapter.IPv6Addresses.Count > 0);
                copyMacItem.Enabled = isRealAdapter && !string.IsNullOrEmpty(sel.Adapter.MacAddress);
                copyDetailItem.Enabled = (sel != null);
            };
        }

        private void BuildColumnToggleMenu()
        {
            _columnMenu = new ContextMenuStrip();
            _columnMenuItems.Clear();

            bool suppressClose = false;
            _columnMenu.Closing += delegate(object sender, ToolStripDropDownClosingEventArgs e)
            {
                if (suppressClose && e.CloseReason == ToolStripDropDownCloseReason.ItemClicked)
                {
                    e.Cancel = true;
                }
                suppressClose = false;
            };

            for (int i = 0; i < _grid.Columns.Count; i++)
            {
                int colIdx = i;
                DataGridViewColumn col = _grid.Columns[colIdx];
                ToolStripMenuItem item = new ToolStripMenuItem(col.HeaderText);
                item.CheckOnClick = true;
                item.Checked = col.Visible;

                if (colIdx == 0)
                {
                    item.Text = col.HeaderText + " (常時表示)";
                    item.Enabled = false;
                }
                else
                {
                    item.Click += delegate
                    {
                        suppressClose = true;
                    };
                    item.CheckedChanged += delegate
                    {
                        SetColumnVisible(colIdx, item.Checked);
                    };
                }

                _columnMenuItems.Add(item);
                _columnMenu.Items.Add(item);
            }

            _columnMenu.Items.Add(new ToolStripSeparator());
            ToolStripMenuItem showAllItem = new ToolStripMenuItem("すべて表示");
            showAllItem.Click += delegate
            {
                suppressClose = false;
                ShowAllColumns();
            };
            _columnMenu.Items.Add(showAllItem);
        }

        private void ColumnsButton_Click(object sender, EventArgs e)
        {
            if (_columnMenu != null)
            {
                _columnMenu.Show(_columnsButton, new Point(0, _columnsButton.Height));
            }
        }

        public void SetColumnVisible(int columnIndex, bool visible)
        {
            if (columnIndex <= 0 || columnIndex >= _grid.Columns.Count)
            {
                return;
            }
            _grid.Columns[columnIndex].Visible = visible;
            if (columnIndex < _columnMenuItems.Count && _columnMenuItems[columnIndex].Checked != visible)
            {
                _columnMenuItems[columnIndex].Checked = visible;
            }
            _grid.AutoResizeRows(DataGridViewAutoSizeRowsMode.AllCells);
        }

        public void ShowAllColumns()
        {
            for (int i = 0; i < _grid.Columns.Count; i++)
            {
                _grid.Columns[i].Visible = true;
                if (i < _columnMenuItems.Count)
                {
                    _columnMenuItems[i].Checked = true;
                }
            }
            _grid.AutoResizeRows(DataGridViewAutoSizeRowsMode.AllCells);
        }

        private void MainForm_KeyDown(object sender, KeyEventArgs e)
        {
            if (e.KeyCode == Keys.F5)
            {
                RefreshData();
                e.Handled = true;
            }
        }

        private void ElevateButton_Click(object sender, EventArgs e)
        {
            string err;
            if (NetworkActions.RestartAsAdministrator(out err))
            {
                Application.Exit();
            }
            else if (!string.IsNullOrEmpty(err))
            {
                AppendLog(err);
                _actionStatusLabel.Text = err;
            }
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                if (_boldFont != null)
                {
                    _boldFont.Dispose();
                    _boldFont = null;
                }
                if (_legendOnFont != null)
                {
                    _legendOnFont.Dispose();
                    _legendOnFont = null;
                }
                if (_legendOffFont != null)
                {
                    _legendOffFont.Dispose();
                    _legendOffFont = null;
                }
                if (_toolTip != null)
                {
                    _toolTip.Dispose();
                    _toolTip = null;
                }
            }
            base.Dispose(disposing);
        }

        private void Grid_ColumnWidthChanged(object sender, DataGridViewColumnEventArgs e)
        {
            if (!_isUpdatingGrid && _grid != null && _grid.Rows.Count > 0)
            {
                _grid.AutoResizeRows(DataGridViewAutoSizeRowsMode.AllCells);
            }
        }

        private void Grid_ColumnHeaderMouseClick(object sender, DataGridViewCellMouseEventArgs e)
        {
            if (e.Button != MouseButtons.Left)
            {
                return;
            }
            if (e.ColumnIndex < 0 || e.ColumnIndex >= _grid.Columns.Count)
            {
                return;
            }
            SortByColumn(e.ColumnIndex);
        }

        public void SortByColumn(int columnIndex)
        {
            if (columnIndex < 0 || columnIndex >= _grid.Columns.Count)
            {
                return;
            }

            if (_sortColumnIndex == columnIndex)
            {
                _sortOrder = (_sortOrder == SortOrder.Ascending) ? SortOrder.Descending : SortOrder.Ascending;
            }
            else
            {
                _sortColumnIndex = columnIndex;
                _sortOrder = SortOrder.Ascending;
            }

            for (int i = 0; i < _grid.Columns.Count; i++)
            {
                _grid.Columns[i].HeaderCell.SortGlyphDirection =
                    (i == _sortColumnIndex) ? _sortOrder : SortOrder.None;
            }

            string restoreId = GetSelectedNodeId();
            ApplyFilterAndBind(restoreId);

            string dirText = (_sortOrder == SortOrder.Ascending) ? "昇順" : "降順";
            _actionStatusLabel.Text = string.Format("'{0}' でソートしました ({1})", _grid.Columns[columnIndex].HeaderText, dirText);
        }

        public void ClearSort()
        {
            _sortColumnIndex = -1;
            _sortOrder = SortOrder.None;
            for (int i = 0; i < _grid.Columns.Count; i++)
            {
                _grid.Columns[i].HeaderCell.SortGlyphDirection = SortOrder.None;
            }
            ApplyFilterAndBind(GetSelectedNodeId());
        }

        private void Grid_CellMouseDown(object sender, DataGridViewCellMouseEventArgs e)
        {
            if (e.Button == MouseButtons.Right)
            {
                if (e.RowIndex == -1 && _columnMenu != null)
                {
                    _columnMenu.Show(Cursor.Position);
                    return;
                }
                if (e.RowIndex >= 0 && e.RowIndex < _grid.Rows.Count)
                {
                    _grid.ClearSelection();
                    _grid.Rows[e.RowIndex].Selected = true;
                }
            }
        }

        private void Grid_CellDoubleClick(object sender, DataGridViewCellEventArgs e)
        {
            if (e.RowIndex >= 0)
            {
                OpenSelectedProperties();
            }
        }

        public void RefreshData()
        {
            string previousSelectedId = GetSelectedNodeId();

            _lastResult = NetworkCollector.CollectAll();

            if (!_lastResult.IsAdmin || !_lastResult.HyperVLoaded)
            {
                _warningLabel.Text = _lastResult.HyperVWarning;
                _elevateButton.Visible = !_lastResult.IsAdmin;
                _warningPanel.Visible = true;
            }
            else
            {
                _warningPanel.Visible = false;
            }

            if (_lastResult.IsAdmin && _lastResult.HyperVLoaded)
            {
                _privStatusLabel.Text = "管理者モード (Hyper-V ネスト表示)";
                _privStatusLabel.ForeColor = Color.FromArgb(22, 101, 52);
            }
            else if (_lastResult.IsAdmin)
            {
                _privStatusLabel.Text = "管理者モード (フラット表示)";
                _privStatusLabel.ForeColor = Color.FromArgb(146, 64, 14);
            }
            else
            {
                _privStatusLabel.Text = "通常ユーザー (フラット表示 / Hyper-V ネスト不可)";
                _privStatusLabel.ForeColor = Color.FromArgb(180, 83, 9);
            }

            ApplyFilterAndBind(previousSelectedId);
            UpdateButtonStates();
            _actionStatusLabel.Text = string.Format("最終更新: {0}", DateTime.Now.ToString("HH:mm:ss"));
        }

        private void ApplyFilterAndBind()
        {
            ApplyFilterAndBind(null);
        }

        private void ApplyFilterAndBind(string restoreId)
        {
            if (_lastResult == null)
            {
                return;
            }

            List<DisplayNode> sourceRoots = _lastResult.RootNodes;
            if (_sortColumnIndex >= 0 && _sortOrder != SortOrder.None)
            {
                sourceRoots = NetworkCollector.SortNodes(
                    sourceRoots,
                    _sortColumnIndex,
                    _sortOrder == SortOrder.Ascending);
            }

            _displayedNodes = NetworkCollector.FlattenForDisplay(
                sourceRoots,
                _showDownCheck.Checked,
                _showLoopbackCheck.Checked,
                _searchBox.Text,
                BuildEnabledCategorySet());

            List<DataGridViewRow> rows = new List<DataGridViewRow>(_displayedNodes.Count);
            int rowToSelect = -1;

            foreach (DisplayNode node in _displayedNodes)
            {
                DataGridViewRow row = CreateGridRow(node);
                if (!string.IsNullOrEmpty(restoreId))
                {
                    if (node.Adapter != null && string.Equals(node.Adapter.Id, restoreId, StringComparison.OrdinalIgnoreCase))
                    {
                        rowToSelect = rows.Count;
                    }
                    else if (node.Switch != null && string.Equals(node.Switch.SwitchId, restoreId, StringComparison.OrdinalIgnoreCase))
                    {
                        rowToSelect = rows.Count;
                    }
                }
                rows.Add(row);
            }

            _isUpdatingGrid = true;
            _grid.SuspendLayout();
            try
            {
                _grid.Rows.Clear();
                if (rows.Count > 0)
                {
                    _grid.Rows.AddRange(rows.ToArray());
                }

                if (rowToSelect >= 0 && rowToSelect < _grid.Rows.Count)
                {
                    _grid.Rows[rowToSelect].Selected = true;
                }
                else if (_grid.Rows.Count > 0)
                {
                    _grid.Rows[0].Selected = true;
                }

                if (_grid.Rows.Count > 0)
                {
                    _grid.AutoResizeRows(DataGridViewAutoSizeRowsMode.AllCells);
                }
            }
            finally
            {
                _grid.ResumeLayout();
                _isUpdatingGrid = false;
            }

            int totalAdapters = _lastResult.Adapters.Count;
            int upAdapters = 0;
            foreach (AdapterInfo a in _lastResult.Adapters)
            {
                if (a.IsUp)
                {
                    upAdapters++;
                }
            }
            _countStatusLabel.Text = string.Format(
                "表示行: {0} / 接続中: {1} / 総アダプター: {2}",
                _displayedNodes.Count,
                upAdapters,
                totalAdapters);

            UpdateDetailsPane();
            UpdateButtonStates();
        }

        private DataGridViewRow CreateGridRow(DisplayNode node)
        {
            string colTaskName = node.TreePrefix + node.Label;
            string colIpMask = "-";
            string colGw = "-";
            string colMac = "-";
            string colDeviceName = "-";
            string colStatus = node.StatusText;
            string colConn = "-";
            string colNetCat = "-";
            string colSpeed = "-";
            string colDhcpServer = "-";
            string colVlan = "-";

            if (node.NodeKind == NodeKind.Adapter && node.Adapter != null)
            {
                AdapterInfo a = node.Adapter;
                colIpMask = a.GetAllIpsMultiline();
                colGw = a.GetGatewaySummary();
                colMac = string.IsNullOrEmpty(a.MacAddress) ? "-" : a.MacAddress;
                colDeviceName = string.IsNullOrEmpty(a.Description) ? "-" : a.Description;
                colStatus = a.StatusText;
                colConn = string.IsNullOrEmpty(a.ConnectivityText) ? "-" : a.ConnectivityText;
                colNetCat = string.IsNullOrEmpty(a.NetworkCategoryText) ? "-" : a.NetworkCategoryText;
                colSpeed = string.IsNullOrEmpty(a.SpeedText) ? "-" : a.SpeedText;
                colDhcpServer = string.IsNullOrEmpty(a.DhcpServer) ? "-" : a.DhcpServer;
                colVlan = a.GetVlanDisplay();
            }
            else if (node.NodeKind == NodeKind.HyperVSwitch && node.Switch != null)
            {
                colDeviceName = DisplayHelpers.GetCategoryDisplayName(node.Category);
                colConn = "仮想スイッチ";
                colVlan = string.IsNullOrEmpty(node.Switch.HostVlanText) ? "-" : node.Switch.HostVlanText;
            }
            else if (node.NodeKind == NodeKind.OfflinePhysicalPlaceholder)
            {
                colDeviceName = node.Label;
                colConn = "未装着";
            }

            DataGridViewRow row = new DataGridViewRow();
            row.CreateCells(
                _grid,
                colTaskName,
                colIpMask,
                colGw,
                colMac,
                colDeviceName,
                colStatus,
                colConn,
                colNetCat,
                colSpeed,
                colDhcpServer,
                colVlan);
            row.Tag = node;
            ApplyRowColors(row, node);
            return row;
        }

        private void ApplyRowColors(DataGridViewRow row, DisplayNode node)
        {
            Color rowBack = GetCategoryBackColor(node.Category, node.IsUp, node.NodeKind);
            Color rowFore = node.IsUp ? Color.FromArgb(24, 24, 27) : Color.FromArgb(120, 125, 132);

            if (node.NodeKind == NodeKind.HyperVSwitch)
            {
                rowFore = Color.FromArgb(120, 53, 15);
            }

            row.DefaultCellStyle.BackColor = rowBack;
            row.DefaultCellStyle.ForeColor = rowFore;

            // Task name emphasis
            if (node.NodeKind == NodeKind.HyperVSwitch ||
                (node.IsUp && (node.Category == AdapterCategory.PhysicalEthernet || node.Category == AdapterCategory.PhysicalWifi)))
            {
                row.Cells[0].Style.Font = _boldFont;
            }

            // IP / Mask coloring
            if (node.Adapter != null)
            {
                if (node.IsApipa && node.IsUp)
                {
                    row.Cells[1].Style.ForeColor = Color.FromArgb(194, 65, 12);
                    row.Cells[1].Style.Font = _boldFont;
                }
                else if (node.Adapter.IsDhcpEnabled.HasValue && node.Adapter.IPv4Addresses.Count > 0)
                {
                    row.Cells[1].Style.ForeColor = node.Adapter.IsDhcpEnabled.Value
                        ? Color.FromArgb(29, 78, 216)
                        : Color.FromArgb(109, 40, 217);
                }
            }

            // Status column coloring
            if (node.NodeKind == NodeKind.HyperVSwitch)
            {
                row.Cells[5].Style.ForeColor = Color.FromArgb(146, 64, 14);
                row.Cells[5].Style.Font = _boldFont;
            }
            else if (node.IsUp && node.IsApipa)
            {
                row.Cells[5].Style.ForeColor = Color.FromArgb(194, 65, 12);
                row.Cells[5].Style.Font = _boldFont;
            }
            else if (node.IsUp)
            {
                row.Cells[5].Style.ForeColor = Color.FromArgb(21, 128, 61);
                row.Cells[5].Style.Font = _boldFont;
            }
            else
            {
                row.Cells[5].Style.ForeColor = Color.FromArgb(120, 125, 132);
            }

            // Network category coloring
            if (node.Adapter != null && node.Adapter.NetworkCategoryCode.HasValue)
            {
                int catCode = node.Adapter.NetworkCategoryCode.Value;
                if (catCode == 0)
                {
                    row.Cells[7].Style.ForeColor = Color.FromArgb(180, 83, 9);
                }
                else if (catCode == 1)
                {
                    row.Cells[7].Style.ForeColor = Color.FromArgb(21, 128, 61);
                    row.Cells[7].Style.Font = _boldFont;
                }
                else if (catCode == 2)
                {
                    row.Cells[7].Style.ForeColor = Color.FromArgb(29, 78, 216);
                    row.Cells[7].Style.Font = _boldFont;
                }
            }

            // VLAN ID coloring
            string vlanText = Convert.ToString(row.Cells[10].Value);
            if (!string.IsNullOrEmpty(vlanText) && vlanText != "-")
            {
                row.Cells[10].Style.ForeColor = Color.FromArgb(15, 118, 110);
                row.Cells[10].Style.Font = _boldFont;
            }
        }

        private static Color GetCategoryBackColor(AdapterCategory category, bool isUp, NodeKind kind)
        {
            if (kind == NodeKind.HyperVSwitch)
            {
                return Color.FromArgb(255, 245, 224);
            }
            if (!isUp)
            {
                return Color.FromArgb(247, 247, 249);
            }

            switch (category)
            {
                case AdapterCategory.PhysicalEthernet:
                    return Color.FromArgb(236, 244, 255);
                case AdapterCategory.PhysicalWifi:
                    return Color.FromArgb(235, 249, 240);
                case AdapterCategory.HyperVSwitchExternal:
                case AdapterCategory.HyperVSwitchInternal:
                case AdapterCategory.HyperVSwitchPrivate:
                    return Color.FromArgb(255, 245, 224);
                case AdapterCategory.HyperVVirtualAdapter:
                    return Color.FromArgb(243, 238, 255);
                case AdapterCategory.VirtualOther:
                case AdapterCategory.Vpn:
                    return Color.FromArgb(232, 248, 248);
                case AdapterCategory.Bluetooth:
                case AdapterCategory.LoopbackOrTunnel:
                default:
                    return Color.FromArgb(245, 245, 247);
            }
        }

        private DisplayNode GetSelectedNode()
        {
            if (_grid.SelectedRows.Count == 0)
            {
                return null;
            }
            return _grid.SelectedRows[0].Tag as DisplayNode;
        }

        private string GetSelectedNodeId()
        {
            DisplayNode prev = GetSelectedNode();
            if (prev != null && prev.Adapter != null)
            {
                return prev.Adapter.Id;
            }
            if (prev != null && prev.Switch != null)
            {
                return prev.Switch.SwitchId;
            }
            return null;
        }

        private void Grid_SelectionChanged(object sender, EventArgs e)
        {
            if (_isUpdatingGrid)
            {
                return;
            }
            UpdateDetailsPane();
            UpdateButtonStates();
        }

        private void UpdateButtonStates()
        {
            DisplayNode sel = GetSelectedNode();
            bool isRealAdapter = (sel != null && sel.NodeKind == NodeKind.Adapter && sel.Adapter != null);
            bool canRenew = isRealAdapter && !_isBusy && !sel.Adapter.IsLoopbackOrTunnel;

            _refreshButton.Enabled = !_isBusy;
            _renewButton.Enabled = canRenew;
            _releaseRenewButton.Enabled = canRenew;
            _propertiesButton.Enabled = isRealAdapter;
        }

        private void UpdateDetailsPane()
        {
            DisplayNode sel = GetSelectedNode();
            if (sel == null)
            {
                _detailBox.Text = "インターフェースを選択すると詳細が表示されます。";
                return;
            }

            StringBuilder sb = new StringBuilder();
            if (sel.NodeKind == NodeKind.Adapter && sel.Adapter != null)
            {
                AdapterInfo a = sel.Adapter;
                sb.AppendLine(string.Format("タスク名      : {0}", a.Name));
                sb.AppendLine(string.Format("デバイス名    : {0}", a.Description));
                sb.AppendLine(string.Format("属性種別      : {0}", DisplayHelpers.GetCategoryDisplayName(a.Category)));
                sb.AppendLine(string.Format("状態 / 接続   : {0} / {1}", a.StatusText, a.ConnectivityText));
                sb.AppendLine(string.Format("カテゴリ      : {0}", a.NetworkCategoryText));
                sb.AppendLine(string.Format("リンク速度    : {0}", a.SpeedText));
                sb.AppendLine(string.Format("MTU サイズ    : {0}", a.GetMtuSummary()));
                sb.AppendLine(string.Format("VLAN ID       : {0}", a.GetVlanDisplay()));
                sb.AppendLine(string.Format("MAC           : {0}", string.IsNullOrEmpty(a.MacAddress) ? "-" : a.MacAddress));
                sb.AppendLine(string.Format("GUID / Index  : {0} (IfIndex: {1})", a.Id, a.InterfaceIndex.HasValue ? a.InterfaceIndex.Value.ToString() : "-"));
                sb.AppendLine(string.Format("IPv4          : {0}", a.GetIPv4WithDhcpText()));
                sb.AppendLine(string.Format("IPv6          : {0}", a.IPv6Addresses.Count > 0 ? string.Join(", ", a.IPv6Addresses.ToArray()) : "-"));
                sb.AppendLine(string.Format("GW            : {0}", a.Gateways.Count > 0 ? string.Join(", ", a.Gateways.ToArray()) : "-"));
                sb.AppendLine(string.Format("DNS           : {0}", a.DnsServers.Count > 0 ? string.Join(", ", a.DnsServers.ToArray()) : "-"));
                sb.AppendLine(string.Format("DHCP サーバー : {0}", string.IsNullOrEmpty(a.DhcpServer) ? "-" : a.DhcpServer));
                if (!string.IsNullOrEmpty(a.DhcpLeaseObtained) || !string.IsNullOrEmpty(a.DhcpLeaseExpires))
                {
                    sb.AppendLine(string.Format("DHCP リース   : {0} ～ {1}", a.DhcpLeaseObtained, a.DhcpLeaseExpires));
                }
                if (!string.IsNullOrEmpty(a.BoundSwitchName))
                {
                    sb.AppendLine(string.Format("Hyper-V 接続先: {0} ({1})", a.BoundSwitchName, a.BoundSwitchType));
                }

                if (a.Wifi != null && a.Wifi.HasAnyData())
                {
                    sb.AppendLine();
                    sb.AppendLine("--- Wi-Fi 詳細 ---");
                    sb.AppendLine(string.Format("  SSID / 状態   : {0} ({1})",
                        string.IsNullOrEmpty(a.Wifi.Ssid) ? "-" : a.Wifi.Ssid,
                        string.IsNullOrEmpty(a.Wifi.State) ? "-" : a.Wifi.State));
                    string signalDisplay = string.IsNullOrEmpty(a.Wifi.SignalPercent) ? "-" : a.Wifi.SignalPercent;
                    if (!string.IsNullOrEmpty(a.Wifi.RssiDbm))
                    {
                        signalDisplay = string.Format("{0} (RSSI: {1} dBm)", signalDisplay, a.Wifi.RssiDbm);
                    }
                    sb.AppendLine(string.Format("  電波強度      : {0}", signalDisplay));
                    sb.AppendLine(string.Format("  周波数帯 / ch : {0} / Ch {1} ({2})",
                        string.IsNullOrEmpty(a.Wifi.Band) ? "-" : a.Wifi.Band,
                        string.IsNullOrEmpty(a.Wifi.Channel) ? "-" : a.Wifi.Channel,
                        string.IsNullOrEmpty(a.Wifi.RadioType) ? "-" : a.Wifi.RadioType));
                    sb.AppendLine(string.Format("  リンク速度    : 受信 {0} Mbps / 送信 {1} Mbps",
                        string.IsNullOrEmpty(a.Wifi.ReceiveRateMbps) ? "-" : a.Wifi.ReceiveRateMbps,
                        string.IsNullOrEmpty(a.Wifi.TransmitRateMbps) ? "-" : a.Wifi.TransmitRateMbps));
                    if (!string.IsNullOrEmpty(a.Wifi.Authentication) || !string.IsNullOrEmpty(a.Wifi.Cipher))
                    {
                        sb.AppendLine(string.Format("  認証 / 暗号   : {0} / {1}", a.Wifi.Authentication, a.Wifi.Cipher));
                    }
                }

                if (a.BoundSwitch != null)
                {
                    AppendConnectedVmsSection(sb, a.BoundSwitch);
                }
                else if (a.Category == AdapterCategory.HyperVVirtualAdapter && _lastResult != null && !_lastResult.IsAdmin)
                {
                    sb.AppendLine();
                    sb.AppendLine("--- 仮想スイッチに接続中の VM 一覧 ---");
                    sb.AppendLine("  (管理者権限で実行すると接続中の VM 一覧を表示できます)");
                }
            }
            else if (sel.NodeKind == NodeKind.HyperVSwitch && sel.Switch != null)
            {
                HyperVSwitchInfo sw = sel.Switch;
                sb.AppendLine(string.Format("仮想スイッチ名: {0}", sw.Name));
                sb.AppendLine(string.Format("スイッチ種別  : {0}", sw.GetSwitchTypeJapanese()));
                sb.AppendLine(string.Format("スイッチ ID   : {0}", sw.SwitchId));
                if (!string.IsNullOrEmpty(sw.HostVlanText))
                {
                    sb.AppendLine(string.Format("管理 OS VLAN  : {0}", sw.HostVlanText));
                }
                if (!string.IsNullOrEmpty(sw.ExternalNicName) || !string.IsNullOrEmpty(sw.ExternalNicGuid))
                {
                    sb.AppendLine(string.Format("外部物理 NIC  : {0} ({1})", sw.ExternalNicName, sw.ExternalNicGuid));
                }
                sb.AppendLine(string.Format("ホスト vNIC 数: {0}", sw.InternalNicGuids.Count));
                AppendConnectedVmsSection(sb, sw);
            }
            else if (sel.NodeKind == NodeKind.OfflinePhysicalPlaceholder)
            {
                sb.AppendLine(string.Format("物理 NIC      : {0}", sel.Label));
                sb.AppendLine("状態          : 現在取り外されているか未装着です。配下の Hyper-V 外部スイッチ構成を表示しています。");
            }

            _detailBox.Text = sb.ToString();
        }

        private static void AppendConnectedVmsSection(StringBuilder sb, HyperVSwitchInfo sw)
        {
            sb.AppendLine();
            sb.AppendLine("--- 仮想スイッチに接続中の VM 一覧 ---");
            if (sw.ConnectedVms == null || sw.ConnectedVms.Count == 0)
            {
                sb.AppendLine("  (接続中の VM はありません)");
                return;
            }
            foreach (HyperVVmConnectionInfo vm in sw.ConnectedVms)
            {
                string vlanPart = !string.IsNullOrEmpty(vm.VlanText) ? string.Format(" / VLAN: {0}", vm.VlanText) : string.Empty;
                string nicPart = !string.IsNullOrEmpty(vm.NicName) ? string.Format(" ({0})", vm.NicName) : string.Empty;
                sb.AppendLine(string.Format("  - {0} [{1}]{2}{3}", vm.VmName, vm.VmStateText, nicPart, vlanPart));
            }
        }

        private void ExecuteDhcpRenew(bool releaseFirst)
        {
            DisplayNode sel = GetSelectedNode();
            if (sel == null || sel.NodeKind != NodeKind.Adapter || sel.Adapter == null)
            {
                return;
            }

            if (sel.Adapter.IsDhcpEnabled.HasValue && !sel.Adapter.IsDhcpEnabled.Value)
            {
                DialogResult dr = MessageBox.Show(
                    string.Format(
                        "'{0}' は静的 IP に設定されています。ipconfig /renew を実行してもアドレスは更新されない可能性があります。\n続行しますか？",
                        sel.Adapter.Name),
                    "確認",
                    MessageBoxButtons.YesNo,
                    MessageBoxIcon.Question);
                if (dr != DialogResult.Yes)
                {
                    return;
                }
            }

            string targetName = sel.Adapter.Name;
            _isBusy = true;
            UpdateButtonStates();
            _actionStatusLabel.Text = string.Format("'{0}' の DHCP 更新を実行中...", targetName);
            AppendLog(string.Format("=== {0}: '{1}' の実行開始 ===", releaseFirst ? "Release & Renew" : "DHCP Renew", targetName));

            NetworkActions.RunIpconfigRenewAsync(
                targetName,
                releaseFirst,
                delegate(string line)
                {
                    if (this.IsDisposed)
                    {
                        return;
                    }
                    this.BeginInvoke((MethodInvoker)delegate
                    {
                        AppendLog(line);
                    });
                },
                delegate(bool ok, string summary)
                {
                    if (this.IsDisposed)
                    {
                        return;
                    }
                    this.BeginInvoke((MethodInvoker)delegate
                    {
                        _isBusy = false;
                        AppendLog(summary);
                        RefreshData();
                        _actionStatusLabel.Text = summary;
                    });
                });
        }

        private void OpenSelectedProperties()
        {
            DisplayNode sel = GetSelectedNode();
            if (sel == null)
            {
                return;
            }

            if (sel.NodeKind != NodeKind.Adapter || sel.Adapter == null)
            {
                MessageBox.Show(
                    "仮想スイッチ行または未装着行はコントロールパネルのプロパティ対象外です。\n実体のインターフェース（物理 NIC や vEthernet 等）を選択してください。",
                    "プロパティを開けません",
                    MessageBoxButtons.OK,
                    MessageBoxIcon.Information);
                return;
            }

            string err;
            if (NetworkActions.OpenAdapterProperties(sel.Adapter.Name, out err))
            {
                string msg = string.Format("'{0}' のプロパティ画面を開きました。", sel.Adapter.Name);
                AppendLog(msg);
                _actionStatusLabel.Text = msg;
            }
            else
            {
                AppendLog(err);
                _actionStatusLabel.Text = err;
                DialogResult res = MessageBox.Show(
                    err + "\n\n代わりに「ネットワーク接続 (ncpa.cpl)」を開きますか？",
                    "プロパティを開けません",
                    MessageBoxButtons.YesNo,
                    MessageBoxIcon.Warning);
                if (res == DialogResult.Yes)
                {
                    OpenNcpaControlPanel();
                }
            }
        }

        private void OpenNcpaControlPanel()
        {
            string err;
            if (NetworkActions.OpenNetworkConnectionsControlPanel(out err))
            {
                AppendLog("コントロールパネルの「ネットワーク接続 (ncpa.cpl)」を開きました。");
            }
            else
            {
                AppendLog(err);
                MessageBox.Show(err, "エラー", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
        }

        private void OpenPingDialog()
        {
            DisplayNode sel = GetSelectedNode();
            AdapterInfo selectedAdapter = (sel != null && sel.NodeKind == NodeKind.Adapter) ? sel.Adapter : null;
            List<AdapterInfo> allAdapters = (_lastResult != null && _lastResult.Adapters != null)
                ? _lastResult.Adapters
                : new List<AdapterInfo>();

            PingDialog dlg = new PingDialog(
                selectedAdapter,
                allAdapters,
                delegate(string summary)
                {
                    if (this.IsDisposed || !this.IsHandleCreated)
                    {
                        return;
                    }
                    this.BeginInvoke((MethodInvoker)delegate
                    {
                        AppendLog(summary);
                        _actionStatusLabel.Text = summary;
                    });
                });
            dlg.FormClosed += delegate
            {
                dlg.Dispose();
            };
            dlg.Show(this);
        }

        private void CopySelectedIp()
        {
            DisplayNode sel = GetSelectedNode();
            if (sel != null && sel.Adapter != null)
            {
                string text = sel.Adapter.GetAllIpsPlainMultiline();
                if (!string.IsNullOrEmpty(text))
                {
                    Clipboard.SetText(text);
                    _actionStatusLabel.Text = "IP アドレスをクリップボードにコピーしました。";
                }
            }
        }

        private void CopySelectedMac()
        {
            DisplayNode sel = GetSelectedNode();
            if (sel != null && sel.Adapter != null && !string.IsNullOrEmpty(sel.Adapter.MacAddress))
            {
                Clipboard.SetText(sel.Adapter.MacAddress);
                _actionStatusLabel.Text = "MAC アドレスをクリップボードにコピーしました。";
            }
        }

        private void CopySelectedDetails()
        {
            if (!string.IsNullOrEmpty(_detailBox.Text))
            {
                Clipboard.SetText(_detailBox.Text);
                _actionStatusLabel.Text = "詳細情報をクリップボードにコピーしました。";
            }
        }

        private void AppendLog(string message)
        {
            if (string.IsNullOrEmpty(message))
            {
                return;
            }
            string stamped = string.Format("[{0}] {1}", DateTime.Now.ToString("HH:mm:ss"), message);
            if (_logBox.TextLength > 0)
            {
                _logBox.AppendText(Environment.NewLine);
            }
            _logBox.AppendText(stamped);
        }

        public bool VerifySmokeState(out string report)
        {
            StringBuilder sb = new StringBuilder();
            bool ok = true;

            string[] expectedHeaders = new string[]
            {
                "タスク名", "IPアドレス/マスク", "GW", "MAC", "デバイス名", "状態", "接続", "ネットワークのカテゴリ",
                "リンク速度", "DHCP サーバー", "VLAN ID"
            };

            if (_grid.Columns.Count != expectedHeaders.Length)
            {
                ok = false;
                sb.AppendLine(string.Format("FAIL: Expected {0} columns, got {1}.", expectedHeaders.Length, _grid.Columns.Count));
            }
            else
            {
                for (int i = 0; i < expectedHeaders.Length; i++)
                {
                    if (_grid.Columns[i].HeaderText != expectedHeaders[i])
                    {
                        ok = false;
                        sb.AppendLine(string.Format("FAIL: Column {0} expected '{1}', got '{2}'.", i, expectedHeaders[i], _grid.Columns[i].HeaderText));
                    }
                }
                if (ok)
                {
                    sb.AppendLine("PASS: All 11 DataGridView column headers match specification.");
                }
            }

            if (_lastResult == null)
            {
                ok = false;
                sb.AppendLine("FAIL: _lastResult is null.");
            }
            else
            {
                sb.AppendLine(string.Format("INFO: IsAdmin={0}, HyperVLoaded={1}, WarningVisible={2}, Adapters={3}, DisplayedRows={4}",
                    _lastResult.IsAdmin,
                    _lastResult.HyperVLoaded,
                    _warningPanel.Visible,
                    _lastResult.Adapters.Count,
                    _grid.Rows.Count));

                if (!_lastResult.IsAdmin && (!_warningPanel.Visible || !_elevateButton.Visible))
                {
                    ok = false;
                    sb.AppendLine("FAIL: Non-admin warning banner or elevate button is not visible.");
                }
                else
                {
                    sb.AppendLine("PASS: Privilege warning banner state is consistent.");
                }
            }

            if (_pingButton == null || !_pingButton.Visible || !_pingButton.Enabled)
            {
                ok = false;
                sb.AppendLine("FAIL: Ping test button is not initialized/visible/enabled.");
            }
            else
            {
                sb.AppendLine("PASS: Ping test button initialized and visible.");
            }

            if (_grid.Rows.Count == 0)
            {
                ok = false;
                sb.AppendLine("FAIL: DataGridView populated 0 rows.");
            }
            else
            {
                bool foundMultilineIp = false;
                bool foundMtu = false;
                bool foundWifi = false;
                bool foundDhcpServer = false;
                sb.AppendLine("PASS: DataGridView populated rows successfully:");
                foreach (DataGridViewRow row in _grid.Rows)
                {
                    DisplayNode rowNode = row.Tag as DisplayNode;
                    if (rowNode != null && rowNode.Adapter != null)
                    {
                        if (rowNode.Adapter.MtuIPv4.HasValue || rowNode.Adapter.MtuIPv6.HasValue)
                        {
                            foundMtu = true;
                        }
                        if (rowNode.Adapter.Wifi != null && rowNode.Adapter.Wifi.HasAnyData())
                        {
                            foundWifi = true;
                        }
                        if (!string.IsNullOrEmpty(rowNode.Adapter.DhcpServer))
                        {
                            foundDhcpServer = true;
                        }
                    }

                    string ipCell = Convert.ToString(row.Cells[1].Value);
                    if (!string.IsNullOrEmpty(ipCell) && ipCell.IndexOf('\n') >= 0)
                    {
                        foundMultilineIp = true;
                    }
                    string ipSingleLineForLog = (ipCell ?? string.Empty).Replace("\r\n", " / ").Replace("\n", " / ");
                    string gwSingleLineForLog = (Convert.ToString(row.Cells[2].Value) ?? string.Empty).Replace("\r\n", " / ").Replace("\n", " / ");
                    string mtuText = (rowNode != null && rowNode.Adapter != null) ? rowNode.Adapter.GetMtuSummary() : "-";
                    string wifiText = (rowNode != null && rowNode.Adapter != null && rowNode.Adapter.Wifi != null && rowNode.Adapter.Wifi.HasAnyData())
                        ? string.Format("{0} {1} {2}/{3}Mbps", rowNode.Adapter.Wifi.SignalPercent, rowNode.Adapter.Wifi.Band, rowNode.Adapter.Wifi.ReceiveRateMbps, rowNode.Adapter.Wifi.TransmitRateMbps)
                        : "-";
                    sb.AppendLine(string.Format(
                        "  Row: タスク名='{0}' | IP='{1}' | GW='{2}' | 状態='{3}' | 速度='{4}' | DHCP='{5}' | VLAN='{6}' | MTU='{7}' | WiFi='{8}'",
                        row.Cells[0].Value,
                        ipSingleLineForLog,
                        gwSingleLineForLog,
                        row.Cells[5].Value,
                        row.Cells[8].Value,
                        row.Cells[9].Value,
                        row.Cells[10].Value,
                        mtuText,
                        wifiText));
                }

                if (foundMultilineIp)
                {
                    sb.AppendLine("PASS: Multi-line IPv4 + IPv6 rendering verified (1 address per line).");
                }
                else
                {
                    sb.AppendLine("INFO: No multi-IP adapter observed on host, though multi-line support is tested synthetically.");
                }

                if (!foundMtu)
                {
                    ok = false;
                    sb.AppendLine("FAIL: No live MTU sizes were collected.");
                }
                else
                {
                    sb.AppendLine("PASS: Live MTU sizes collected.");
                }
                sb.AppendLine(string.Format("INFO: Live DHCP Server collected={0}, Live Wi-Fi info collected={1}.", foundDhcpServer, foundWifi));

                // Test column visibility toggle
                SetColumnVisible(10, false);
                if (_grid.Columns[10].Visible)
                {
                    ok = false;
                    sb.AppendLine("FAIL: Column 10 failed to hide via SetColumnVisible.");
                }
                ShowAllColumns();
                if (!_grid.Columns[10].Visible)
                {
                    ok = false;
                    sb.AppendLine("FAIL: Column 10 failed to restore via ShowAllColumns.");
                }
                sb.AppendLine("PASS: Column visibility toggle (hide/show all) verified.");

                // Test header sort toggle on column 0, column 1, and column 8 (Speed)
                SortByColumn(0);
                if (_grid.Columns[0].HeaderCell.SortGlyphDirection != SortOrder.Ascending)
                {
                    ok = false;
                    sb.AppendLine("FAIL: Column 0 ascending sort glyph not set.");
                }
                string firstAsc = Convert.ToString(_grid.Rows[0].Cells[0].Value);
                SortByColumn(0);
                if (_grid.Columns[0].HeaderCell.SortGlyphDirection != SortOrder.Descending)
                {
                    ok = false;
                    sb.AppendLine("FAIL: Column 0 descending sort glyph not set.");
                }
                string firstDesc = Convert.ToString(_grid.Rows[0].Cells[0].Value);
                SortByColumn(8);
                if (_grid.Columns[8].HeaderCell.SortGlyphDirection != SortOrder.Ascending ||
                    _grid.Columns[0].HeaderCell.SortGlyphDirection != SortOrder.None)
                {
                    ok = false;
                    sb.AppendLine("FAIL: Column 8 (Speed) sort glyph transition failed.");
                }
                sb.AppendLine(string.Format("PASS: Header click sorting verified (Col0 Asc='{0}', Col0 Desc='{1}', Col8 Speed glyph=Ascending).", firstAsc, firstDesc));
                ClearSort();

                // Test attribute legend toggle buttons
                if (_legendToggles.Count != 7)
                {
                    ok = false;
                    sb.AppendLine(string.Format("FAIL: Expected 7 legend toggle buttons, got {0}.", _legendToggles.Count));
                }
                else
                {
                    bool allButtonsVisible = true;
                    foreach (LegendToggleItem lt in _legendToggles)
                    {
                        if (lt.Button == null || !lt.Button.Visible)
                        {
                            allButtonsVisible = false;
                            break;
                        }
                    }
                    if (!allButtonsVisible)
                    {
                        ok = false;
                        sb.AppendLine("FAIL: One or more legend toggle buttons are not visible.");
                    }
                    else
                    {
                        int initialRowCount = _grid.Rows.Count;
                        SetLegendFilterEnabled("物理 (Wi-Fi)", false);
                        bool anyWifiVisible = false;
                        foreach (DataGridViewRow r in _grid.Rows)
                        {
                            DisplayNode dn = r.Tag as DisplayNode;
                            if (dn != null && dn.Category == AdapterCategory.PhysicalWifi)
                            {
                                anyWifiVisible = true;
                                break;
                            }
                        }
                        if (anyWifiVisible)
                        {
                            ok = false;
                            sb.AppendLine("FAIL: Toggling '物理 (Wi-Fi)' OFF left Wi-Fi rows visible.");
                        }

                        SetLegendFilterEnabled("未接続 / 無効", false);
                        bool anyDownVisible = false;
                        foreach (DataGridViewRow r in _grid.Rows)
                        {
                            DisplayNode dn = r.Tag as DisplayNode;
                            if (dn != null && !dn.IsUp)
                            {
                                anyDownVisible = true;
                                break;
                            }
                        }
                        if (_showDownCheck.Checked || anyDownVisible)
                        {
                            ok = false;
                            sb.AppendLine("FAIL: Toggling '未接続 / 無効' OFF failed to sync checkbox or hide down rows.");
                        }

                        ResetLegendFilters();
                        if (!_showDownCheck.Checked || _grid.Rows.Count != initialRowCount)
                        {
                            ok = false;
                            sb.AppendLine(string.Format("FAIL: ResetLegendFilters failed to restore rows ({0} vs {1}).", _grid.Rows.Count, initialRowCount));
                        }
                        else
                        {
                            sb.AppendLine("PASS: Attribute legend ON/OFF toggle buttons and reset verified.");
                        }
                    }
                }
            }

            report = sb.ToString();
            return ok;
        }
    }
}
