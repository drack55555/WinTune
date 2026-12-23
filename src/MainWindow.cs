using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Management;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Win32;

namespace WinTune
{
    public class MainWindow : Window
    {
        private const int DWMWA_USE_IMMUTABLE_DARK_MODE = 20;
        private const int DWMWA_USE_IMMUTABLE_DARK_MODE_OLD = 19;

        [DllImport("dwmapi.dll")]
        private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

        // Fluent Dark Palette
        private static readonly Brush BgWindow = FreezeBrush("#0F1117");
        private static readonly Brush BgSidebar = FreezeBrush("#161B22");
        private static readonly Brush BgCard = FreezeBrush("#1C212B");
        private static readonly Brush BgCardHover = FreezeBrush("#222834");
        private static readonly Brush BgInput = FreezeBrush("#0D1017");
        private static readonly Brush BorderBrushDark = FreezeBrush("#2A3140");
        private static readonly Brush AccentBlue = FreezeBrush("#3B82F6");
        private static readonly Brush AccentBlueHover = FreezeBrush("#2563EB");
        private static readonly Brush AccentGreen = FreezeBrush("#10B981");
        private static readonly Brush AccentAmber = FreezeBrush("#F59E0B");
        private static readonly Brush AccentRed = FreezeBrush("#EF4444");
        private static readonly Brush TextPrimary = FreezeBrush("#E6EDF3");
        private static readonly Brush TextMuted = FreezeBrush("#8B949E");
        private static readonly Brush TextSubtle = FreezeBrush("#6E7681");
        private static readonly Brush BadgeGreenBg = FreezeBrush("#122D27");
        private static readonly Brush BadgeAmberBg = FreezeBrush("#2E2312");
        private static readonly Brush BadgeRedBg = FreezeBrush("#31171C");
        private static readonly Brush BadgeBlueBg = FreezeBrush("#15243C");
        private static readonly Brush BadgeNeutralBg = FreezeBrush("#212632");

        // Backend state
        private readonly TweakEngine _engine = new TweakEngine();
        private readonly BaselineManager _baseline = new BaselineManager();
        private TweakCatalog _catalog = new TweakCatalog();
        private Dictionary<string, TweakStatusResult> _statuses = new Dictionary<string, TweakStatusResult>(StringComparer.OrdinalIgnoreCase);
        private AppConfig _config;

        // Concurrency & timers
        private DispatcherTimer _telemetryTimer;
        private int _telemetryBusy = 0;
        private int _activeBatchTasks = 0;

        // Navigation & shell UI
        private readonly List<NavButtonEntry> _navButtons = new List<NavButtonEntry>();
        private readonly Grid[] _tabViews = new Grid[5];
        private int _activeTabIndex = 0;
        private TextBlock _headerTitleText;
        private TextBlock _headerSubtitleText;
        private TextBlock _headerProfilePill;
        private TextBlock _sidebarBaselineBadge;
        private TextBlock _sidebarTrayBadge;
        private TextBlock _sidebarTaskStateText;
        private System.Windows.Shapes.Ellipse _footerStatusDot;
        private TextBlock _footerStatusText;

        // Tab 1: Dashboard & Profiles
        private TextBlock _valCpu;
        private ProgressBar _barCpu;
        private TextBlock _valRam;
        private TextBlock _subRam;
        private ProgressBar _barRamUsed;
        private ProgressBar _barRamStandby;
        private TextBlock _valDisk;
        private ProgressBar _barDisk;
        private TextBlock _valPower;
        private TextBlock _subPower;
        private TextBlock _valPowerPlan;
        private TextBlock _subPowerPlan;
        private TextBlock _valSvchost;
        private TextBlock _subSvchost;
        private TextBlock _valVbs;
        private TextBlock _subVbs;
        private TextBlock _valPagefile;
        private TextBlock _subPagefile;
        private Button _btnProfGaming;
        private Button _btnProfBalanced;
        private Button _btnProfBattery;
        private TextBlock _dashTweakSummary;

        // Tab 2: Optimization Catalog
        private string _catalogFilter = "All";
        private readonly Dictionary<string, Button> _filterButtons = new Dictionary<string, Button>(StringComparer.OrdinalIgnoreCase);
        private TextBox _searchBox;
        private StackPanel _catalogListPanel;
        private TextBlock _catalogCountLabel;

        // Tab 3: 8 GB RAM & SSHD Toolkit
        private TextBlock _tkPagefileVal;
        private TextBlock _tkMemCompVal;
        private TextBlock _tkLastAccessVal;
        private TextBlock _tkSvchostVal;
        private TextBlock _defenderStatusLabel;
        private StackPanel _defenderListPanel;
        private StackPanel _bloatListPanel;
        private readonly List<BloatRowItem> _bloatRows = new List<BloatRowItem>();
        private TextBlock _bloatCountLabel;

        // Tab 4: Auto Game Mode & Optimus
        private CheckBox _chkAutoGameMode;
        private CheckBox _chkAutoStandby;
        private CheckBox _chkAutoSysMain;
        private CheckBox _chkAutoDefenderGameMode;
        private CheckBox _chkThermalSafe;
        private TextBlock _trayStatusLabel;
        private StackPanel _gamesListPanel;
        private TextBlock _gamesCountLabel;

        // Tab 5: Safety & Recovery
        private TextBlock _recSysRestoreVal;
        private TextBlock _recBaselineInfoVal;
        private TextBlock _recRegExportPathVal;
        private TextBlock _recScriptPathVal;
        private TextBox _auditLogBox;

        private class NavButtonEntry
        {
            public int Index;
            public Button Button;
            public Border AccentBar;
            public TextBlock TitleBlock;
            public string Title;
            public string Subtitle;
        }

        private class BloatRowItem
        {
            public BloatAppInfo Info;
            public CheckBox CheckBox;
        }

        public MainWindow()
        {
            Title = "WinTune \u2014 Gaming Optimizer for Windows 11";
            Width = 1120;
            Height = 740;
            MinWidth = 960;
            MinHeight = 640;
            WindowStartupLocation = WindowStartupLocation.CenterScreen;
            Background = BgWindow;
            Foreground = TextPrimary;
            FontFamily = new FontFamily("Segoe UI");
            UseLayoutRounding = true;

            SourceInitialized += OnSourceInitializedDarkTitleBar;
            Closing += OnWindowClosingGuard;
            Loaded += OnWindowLoaded;

            _config = SystemToolkit.LoadConfig();
            BuildShellLayout();
            SelectTab(0);
        }

        private void OnSourceInitializedDarkTitleBar(object sender, EventArgs e)
        {
            try
            {
                IntPtr hwnd = new WindowInteropHelper(this).Handle;
                if (hwnd != IntPtr.Zero)
                {
                    int useDark = 1;
                    int hr = DwmSetWindowAttribute(hwnd, DWMWA_USE_IMMUTABLE_DARK_MODE, ref useDark, sizeof(int));
                    if (hr != 0)
                    {
                        DwmSetWindowAttribute(hwnd, DWMWA_USE_IMMUTABLE_DARK_MODE_OLD, ref useDark, sizeof(int));
                    }
                }
            }
            catch
            {
            }
        }

        private void OnWindowClosingGuard(object sender, System.ComponentModel.CancelEventArgs e)
        {
            if (Thread.VolatileRead(ref _activeBatchTasks) > 0)
            {
                MessageBoxResult res = MessageBox.Show(
                    "A WinTune apply, restore, debloat, or diagnostics export task is currently running.\n\n" +
                    "Closing now could leave an operation incomplete. Are you sure you want to exit?",
                    "WinTune \u2014 Operation In Progress",
                    MessageBoxButton.YesNo,
                    MessageBoxImage.Warning);

                if (res != MessageBoxResult.Yes)
                {
                    e.Cancel = true;
                    return;
                }
            }

            if (_telemetryTimer != null)
            {
                _telemetryTimer.Stop();
            }
        }

        private void OnWindowLoaded(object sender, RoutedEventArgs e)
        {
            StartTelemetryLoop();
            RefreshCatalogAndStatusesAsync("Loading tweak catalog and inspecting system state...");
            RefreshToolkitHealthAsync();
            RefreshDefenderFoldersAsync();
            RefreshSafetyOverview();
            RefreshAuditLog();
            UpdateTrayWatcherStatus();
        }

        #region Shell & Navigation Layout

        private void BuildShellLayout()
        {
            Grid root = new Grid();
            root.Background = BgWindow;
            root.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(240) });
            root.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            Border sidebar = BuildSidebar();
            Grid.SetColumn(sidebar, 0);
            root.Children.Add(sidebar);

            Grid mainArea = new Grid();
            mainArea.RowDefinitions.Add(new RowDefinition { Height = new GridLength(60) });
            mainArea.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
            mainArea.RowDefinitions.Add(new RowDefinition { Height = new GridLength(36) });
            Grid.SetColumn(mainArea, 1);
            root.Children.Add(mainArea);

            Border topHeader = BuildTopHeader();
            Grid.SetRow(topHeader, 0);
            mainArea.Children.Add(topHeader);

            Grid tabHost = new Grid();
            tabHost.Margin = new Thickness(0);
            Grid.SetRow(tabHost, 1);
            mainArea.Children.Add(tabHost);

            _tabViews[0] = BuildDashboardTab();
            _tabViews[1] = BuildCatalogTab();
            _tabViews[2] = BuildToolkitTab();
            _tabViews[3] = BuildGameModeTab();
            _tabViews[4] = BuildSafetyTab();

            for (int i = 0; i < _tabViews.Length; i++)
            {
                _tabViews[i].Visibility = Visibility.Collapsed;
                tabHost.Children.Add(_tabViews[i]);
            }

            Border footer = BuildStatusFooter();
            Grid.SetRow(footer, 2);
            mainArea.Children.Add(footer);

            Content = root;
        }

        private Border BuildSidebar()
        {
            Border sidebar = new Border();
            sidebar.Background = BgSidebar;
            sidebar.BorderBrush = BorderBrushDark;
            sidebar.BorderThickness = new Thickness(0, 0, 1, 0);

            Grid sideGrid = new Grid();
            sideGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            sideGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
            sideGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

            // Brand header
            StackPanel brandPanel = new StackPanel { Margin = new Thickness(18, 18, 18, 14) };
            StackPanel titleRow = new StackPanel { Orientation = Orientation.Horizontal };
            TextBlock brandTitle = new TextBlock
            {
                Text = "WinTune",
                FontSize = 20,
                FontWeight = FontWeights.Bold,
                Foreground = TextPrimary
            };
            Border verPill = new Border
            {
                Background = BadgeBlueBg,
                BorderBrush = AccentBlue,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(4),
                Padding = new Thickness(6, 1, 6, 1),
                Margin = new Thickness(8, 3, 0, 0),
                VerticalAlignment = VerticalAlignment.Center
            };
            verPill.Child = new TextBlock
            {
                Text = "v1.0",
                FontSize = 10,
                FontWeight = FontWeights.SemiBold,
                Foreground = AccentBlue
            };
            titleRow.Children.Add(brandTitle);
            titleRow.Children.Add(verPill);

            TextBlock brandSub = new TextBlock
            {
                Text = "Win11 26H2 \u00B7 Gaming Optimizer",
                FontSize = 11.5,
                Foreground = TextMuted,
                Margin = new Thickness(0, 4, 0, 0)
            };
            brandPanel.Children.Add(titleRow);
            brandPanel.Children.Add(brandSub);
            Grid.SetRow(brandPanel, 0);
            sideGrid.Children.Add(brandPanel);

            // Navigation stack
            StackPanel navStack = new StackPanel { Margin = new Thickness(10, 6, 10, 10) };
            AddNavButton(navStack, 0, "\u25C8", "Dashboard & Profiles", "Live telemetry, power profiles & quick Tier 1 optimization");
            AddNavButton(navStack, 1, "\u2630", "Optimization Catalog", "Inspect, filter, apply or revert Tier 1 & Tier 2 tweaks");
            AddNavButton(navStack, 2, "\u25A3", "8 GB RAM & SSHD Toolkit", "Standby RAM purge, Defender game exclusions & debloater");
            AddNavButton(navStack, 3, "\u25B6", "Auto Game Mode & Optimus", "Background game watcher tray & GTX 1050 Ti GPU overrides");
            AddNavButton(navStack, 4, "\u26E8", "Safety & Recovery", "Baseline snapshots, 1-click stock restore, diagnostics & logs");
            Grid.SetRow(navStack, 1);
            sideGrid.Children.Add(navStack);

            // Sidebar status footer
            Border sideFooter = new Border
            {
                Margin = new Thickness(12, 8, 12, 14),
                Padding = new Thickness(12),
                Background = BgCard,
                BorderBrush = BorderBrushDark,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(8)
            };
            StackPanel sfStack = new StackPanel();
            _sidebarBaselineBadge = new TextBlock
            {
                Text = "Baseline: Checking...",
                FontSize = 11.5,
                FontWeight = FontWeights.SemiBold,
                Foreground = TextMuted
            };
            _sidebarTrayBadge = new TextBlock
            {
                Text = "Tray Watcher: Checking...",
                FontSize = 11.5,
                Foreground = TextMuted,
                Margin = new Thickness(0, 4, 0, 0)
            };
            _sidebarTaskStateText = new TextBlock
            {
                Text = "State: Idle",
                FontSize = 11,
                Foreground = TextSubtle,
                Margin = new Thickness(0, 4, 0, 0)
            };
            sfStack.Children.Add(_sidebarBaselineBadge);
            sfStack.Children.Add(_sidebarTrayBadge);
            sfStack.Children.Add(_sidebarTaskStateText);
            sideFooter.Child = sfStack;
            Grid.SetRow(sideFooter, 2);
            sideGrid.Children.Add(sideFooter);

            sidebar.Child = sideGrid;
            return sidebar;
        }

        private void AddNavButton(StackPanel parent, int index, string glyph, string title, string subtitle)
        {
            Button btn = new Button
            {
                Height = 42,
                Margin = new Thickness(0, 0, 0, 4),
                HorizontalContentAlignment = HorizontalAlignment.Stretch,
                VerticalContentAlignment = VerticalAlignment.Center,
                Cursor = Cursors.Hand,
                Background = Brushes.Transparent,
                BorderThickness = new Thickness(0),
                Padding = new Thickness(0)
            };

            ControlTemplate tpl = new ControlTemplate(typeof(Button));
            FrameworkElementFactory bd = new FrameworkElementFactory(typeof(Border));
            bd.Name = "NavBorder";
            bd.SetValue(Border.BackgroundProperty, new TemplateBindingExtension(Control.BackgroundProperty));
            bd.SetValue(Border.CornerRadiusProperty, new CornerRadius(6));
            FrameworkElementFactory cp = new FrameworkElementFactory(typeof(ContentPresenter));
            cp.SetValue(ContentPresenter.VerticalAlignmentProperty, VerticalAlignment.Center);
            cp.SetValue(ContentPresenter.HorizontalAlignmentProperty, HorizontalAlignment.Stretch);
            bd.AppendChild(cp);
            tpl.VisualTree = bd;

            Trigger hoverTrig = new Trigger { Property = UIElement.IsMouseOverProperty, Value = true };
            hoverTrig.Setters.Add(new Setter(Border.BackgroundProperty, BgCardHover, "NavBorder"));
            tpl.Triggers.Add(hoverTrig);
            btn.Template = tpl;

            Grid inner = new Grid();
            inner.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(4) });
            inner.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(28) });
            inner.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            Border accentBar = new Border
            {
                Width = 3,
                Height = 20,
                CornerRadius = new CornerRadius(2),
                Background = Brushes.Transparent,
                HorizontalAlignment = HorizontalAlignment.Left,
                Margin = new Thickness(4, 0, 0, 0)
            };
            Grid.SetColumn(accentBar, 0);

            TextBlock iconBlock = new TextBlock
            {
                Text = glyph,
                FontSize = 13,
                Foreground = TextMuted,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            };
            Grid.SetColumn(iconBlock, 1);

            TextBlock titleBlock = new TextBlock
            {
                Text = title,
                FontSize = 12.5,
                FontWeight = FontWeights.Medium,
                Foreground = TextMuted,
                VerticalAlignment = VerticalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis
            };
            Grid.SetColumn(titleBlock, 2);

            inner.Children.Add(accentBar);
            inner.Children.Add(iconBlock);
            inner.Children.Add(titleBlock);
            btn.Content = inner;

            int capturedIndex = index;
            btn.Click += delegate(object sender, RoutedEventArgs e)
            {
                SelectTab(capturedIndex);
            };

            _navButtons.Add(new NavButtonEntry
            {
                Index = index,
                Button = btn,
                AccentBar = accentBar,
                TitleBlock = titleBlock,
                Title = title,
                Subtitle = subtitle
            });

            parent.Children.Add(btn);
        }

        private void SelectTab(int index)
        {
            if (index < 0 || index >= _tabViews.Length)
            {
                return;
            }

            _activeTabIndex = index;
            for (int i = 0; i < _tabViews.Length; i++)
            {
                _tabViews[i].Visibility = (i == index) ? Visibility.Visible : Visibility.Collapsed;
            }

            for (int i = 0; i < _navButtons.Count; i++)
            {
                NavButtonEntry entry = _navButtons[i];
                bool selected = (entry.Index == index);
                entry.Button.Background = selected ? BgCard : Brushes.Transparent;
                entry.AccentBar.Background = selected ? AccentBlue : Brushes.Transparent;
                entry.TitleBlock.Foreground = selected ? TextPrimary : TextMuted;
                entry.TitleBlock.FontWeight = selected ? FontWeights.SemiBold : FontWeights.Medium;

                if (selected && _headerTitleText != null)
                {
                    _headerTitleText.Text = entry.Title;
                    _headerSubtitleText.Text = entry.Subtitle;
                }
            }

            if (index == 4)
            {
                RefreshSafetyOverview();
                RefreshAuditLog();
            }
            else if (index == 3)
            {
                UpdateTrayWatcherStatus();
            }
        }

        private Border BuildTopHeader()
        {
            Border header = new Border
            {
                Background = BgWindow,
                BorderBrush = BorderBrushDark,
                BorderThickness = new Thickness(0, 0, 0, 1),
                Padding = new Thickness(24, 10, 24, 10)
            };

            Grid grid = new Grid();
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            StackPanel left = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            _headerTitleText = new TextBlock
            {
                Text = "Dashboard & Profiles",
                FontSize = 17,
                FontWeight = FontWeights.SemiBold,
                Foreground = TextPrimary
            };
            _headerSubtitleText = new TextBlock
            {
                Text = "Live telemetry, power profiles & quick Tier 1 optimization",
                FontSize = 11.5,
                Foreground = TextMuted,
                Margin = new Thickness(0, 1, 0, 0)
            };
            left.Children.Add(_headerTitleText);
            left.Children.Add(_headerSubtitleText);
            Grid.SetColumn(left, 0);

            StackPanel rightPills = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                VerticalAlignment = VerticalAlignment.Center
            };

            Border adminPill = CreateBadgeBorder("ADMIN ELEVATED", BadgeGreenBg, AccentGreen);
            adminPill.Margin = new Thickness(0, 0, 8, 0);

            Border profPillBorder = new Border
            {
                Background = BadgeBlueBg,
                BorderBrush = AccentBlue,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(5),
                Padding = new Thickness(9, 4, 9, 4)
            };
            _headerProfilePill = new TextBlock
            {
                Text = "Profile: " + (_config != null ? _config.ActiveProfile : "Balanced"),
                FontSize = 11,
                FontWeight = FontWeights.SemiBold,
                Foreground = AccentBlue
            };
            profPillBorder.Child = _headerProfilePill;

            rightPills.Children.Add(adminPill);
            rightPills.Children.Add(profPillBorder);
            Grid.SetColumn(rightPills, 1);

            grid.Children.Add(left);
            grid.Children.Add(rightPills);
            header.Child = grid;
            return header;
        }

        private Border BuildStatusFooter()
        {
            Border footer = new Border
            {
                Background = BgSidebar,
                BorderBrush = BorderBrushDark,
                BorderThickness = new Thickness(0, 1, 0, 0),
                Padding = new Thickness(20, 0, 20, 0)
            };

            StackPanel row = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                VerticalAlignment = VerticalAlignment.Center
            };
            _footerStatusDot = new System.Windows.Shapes.Ellipse
            {
                Width = 8,
                Height = 8,
                Fill = AccentGreen,
                Margin = new Thickness(0, 0, 8, 0),
                VerticalAlignment = VerticalAlignment.Center
            };
            _footerStatusText = new TextBlock
            {
                Text = "Ready.",
                FontSize = 11.5,
                Foreground = TextMuted,
                VerticalAlignment = VerticalAlignment.Center
            };

            row.Children.Add(_footerStatusDot);
            row.Children.Add(_footerStatusText);
            footer.Child = row;
            return footer;
        }

        #endregion

        #region Tab 1: Dashboard & Profiles

        private Grid BuildDashboardTab()
        {
            Grid wrapper = new Grid();
            ScrollViewer scroll = CreateDarkScrollViewer();
            StackPanel content = new StackPanel { Margin = new Thickness(24, 18, 24, 24) };

            // Telemetry header
            TextBlock teleHeader = CreateSectionTitle("Live Hardware & OS Telemetry (2s Refresh)");
            content.Children.Add(teleHeader);

            UniformGrid teleGrid = new UniformGrid
            {
                Columns = 4,
                Rows = 2,
                Margin = new Thickness(0, 10, 0, 18)
            };

            teleGrid.Children.Add(CreateTelemetryCard("CPU Load (i5-8300H)", out _valCpu, out _barCpu, AccentBlue));
            teleGrid.Children.Add(CreateRamStandbyCard());
            teleGrid.Children.Add(CreateTelemetryCard("ST1000LX015 Disk Activity", out _valDisk, out _barDisk, AccentAmber));
            teleGrid.Children.Add(CreateSimpleInfoCard("Power & Battery", out _valPower, out _subPower));
            teleGrid.Children.Add(CreateSimpleInfoCard("Active Power Plan", out _valPowerPlan, out _subPowerPlan));
            teleGrid.Children.Add(CreateSimpleInfoCard("svchost.exe Processes", out _valSvchost, out _subSvchost));
            teleGrid.Children.Add(CreateSimpleInfoCard("VBS / Memory Integrity", out _valVbs, out _subVbs));
            teleGrid.Children.Add(CreateSimpleInfoCard("Pagefile & Compression", out _valPagefile, out _subPagefile));
            content.Children.Add(teleGrid);

            // Profiles + Quick Baseline Row
            Grid actionRow = new Grid();
            actionRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            actionRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(16) });
            actionRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            // Left: Power Profiles Card
            Border profCard = CreateCardBorder(new Thickness(18));
            StackPanel profStack = new StackPanel();
            profStack.Children.Add(CreateSectionTitle("Laptop-Safe Power Profiles"));
            profStack.Children.Add(new TextBlock
            {
                Text = "Switch power plans tuned for AC thermals or battery longevity without aggressive 100% idle floor heat.",
                FontSize = 12,
                Foreground = TextMuted,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 4, 0, 14)
            });

            StackPanel profBtns = new StackPanel { Orientation = Orientation.Horizontal };
            _btnProfGaming = CreateStyledButton("Gaming (AC)", BgCardHover, TextPrimary, BorderBrushDark);
            _btnProfGaming.Margin = new Thickness(0, 0, 8, 0);
            _btnProfGaming.Click += delegate(object s, RoutedEventArgs e) { ActivatePowerProfileAsync("Gaming"); };

            _btnProfBalanced = CreateStyledButton("Balanced", BgCardHover, TextPrimary, BorderBrushDark);
            _btnProfBalanced.Margin = new Thickness(0, 0, 8, 0);
            _btnProfBalanced.Click += delegate(object s, RoutedEventArgs e) { ActivatePowerProfileAsync("Balanced"); };

            _btnProfBattery = CreateStyledButton("Laptop Battery", BgCardHover, TextPrimary, BorderBrushDark);
            _btnProfBattery.Click += delegate(object s, RoutedEventArgs e) { ActivatePowerProfileAsync("Battery"); };

            profBtns.Children.Add(_btnProfGaming);
            profBtns.Children.Add(_btnProfBalanced);
            profBtns.Children.Add(_btnProfBattery);
            profStack.Children.Add(profBtns);
            UpdateProfileButtonHighlight();

            profCard.Child = profStack;
            Grid.SetColumn(profCard, 0);
            actionRow.Children.Add(profCard);

            // Right: One-Click Safe Baseline & Standby Purge
            Border quickCard = CreateCardBorder(new Thickness(18));
            StackPanel quickStack = new StackPanel();
            quickStack.Children.Add(CreateSectionTitle("Safe Gaming Baseline & 8 GB RAM Relief"));
            _dashTweakSummary = new TextBlock
            {
                Text = "Loading catalog summary...",
                FontSize = 12,
                Foreground = TextMuted,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 4, 0, 14)
            };
            quickStack.Children.Add(_dashTweakSummary);

            StackPanel quickBtns = new StackPanel { Orientation = Orientation.Horizontal };
            Button applyBaselineBtn = CreateStyledButton("Apply Safe Tier 1 Baseline", AccentGreen, Brushes.White, AccentGreen);
            applyBaselineBtn.FontWeight = FontWeights.SemiBold;
            applyBaselineBtn.Padding = new Thickness(16, 9, 16, 9);
            applyBaselineBtn.Margin = new Thickness(0, 0, 10, 0);
            applyBaselineBtn.Click += delegate(object s, RoutedEventArgs e) { ApplyTier1BaselineAsync(); };

            Button purgeBtn = CreateStyledButton("Purge Standby RAM", AccentBlue, Brushes.White, AccentBlue);
            purgeBtn.Padding = new Thickness(14, 9, 14, 9);
            purgeBtn.Click += delegate(object s, RoutedEventArgs e) { PurgeStandbyRamAsync(); };

            quickBtns.Children.Add(applyBaselineBtn);
            quickBtns.Children.Add(purgeBtn);
            quickStack.Children.Add(quickBtns);

            quickCard.Child = quickStack;
            Grid.SetColumn(quickCard, 2);
            actionRow.Children.Add(quickCard);

            content.Children.Add(actionRow);
            scroll.Content = content;
            wrapper.Children.Add(scroll);
            return wrapper;
        }

        private Border CreateTelemetryCard(string title, out TextBlock valueText, out ProgressBar bar, Brush barBrush)
        {
            Border card = CreateCardBorder(new Thickness(14));
            card.Margin = new Thickness(0, 0, 10, 10);
            StackPanel sp = new StackPanel();
            sp.Children.Add(new TextBlock
            {
                Text = title,
                FontSize = 11.5,
                Foreground = TextMuted
            });
            valueText = new TextBlock
            {
                Text = "--",
                FontSize = 20,
                FontWeight = FontWeights.Bold,
                Foreground = TextPrimary,
                Margin = new Thickness(0, 6, 0, 8)
            };
            sp.Children.Add(valueText);

            bar = new ProgressBar
            {
                Minimum = 0,
                Maximum = 100,
                Value = 0,
                Height = 6,
                Background = BgInput,
                Foreground = barBrush,
                BorderThickness = new Thickness(0)
            };
            sp.Children.Add(bar);
            card.Child = sp;
            return card;
        }

        private Border CreateRamStandbyCard()
        {
            Border card = CreateCardBorder(new Thickness(14));
            card.Margin = new Thickness(0, 0, 10, 10);
            StackPanel sp = new StackPanel();
            sp.Children.Add(new TextBlock
            {
                Text = "8 GB RAM & Standby Cache",
                FontSize = 11.5,
                Foreground = TextMuted
            });
            _valRam = new TextBlock
            {
                Text = "-- / -- MB",
                FontSize = 17,
                FontWeight = FontWeights.Bold,
                Foreground = TextPrimary,
                Margin = new Thickness(0, 6, 0, 2)
            };
            _subRam = new TextBlock
            {
                Text = "Standby: -- MB",
                FontSize = 11,
                Foreground = TextMuted,
                Margin = new Thickness(0, 0, 0, 6)
            };
            _barRamUsed = new ProgressBar
            {
                Minimum = 0,
                Maximum = 100,
                Value = 0,
                Height = 5,
                Background = BgInput,
                Foreground = AccentBlue,
                BorderThickness = new Thickness(0),
                Margin = new Thickness(0, 0, 0, 3)
            };
            _barRamStandby = new ProgressBar
            {
                Minimum = 0,
                Maximum = 100,
                Value = 0,
                Height = 4,
                Background = BgInput,
                Foreground = AccentAmber,
                BorderThickness = new Thickness(0)
            };
            sp.Children.Add(_valRam);
            sp.Children.Add(_subRam);
            sp.Children.Add(_barRamUsed);
            sp.Children.Add(_barRamStandby);
            card.Child = sp;
            return card;
        }

        private Border CreateSimpleInfoCard(string title, out TextBlock valueText, out TextBlock subText)
        {
            Border card = CreateCardBorder(new Thickness(14));
            card.Margin = new Thickness(0, 0, 10, 10);
            StackPanel sp = new StackPanel();
            sp.Children.Add(new TextBlock
            {
                Text = title,
                FontSize = 11.5,
                Foreground = TextMuted
            });
            valueText = new TextBlock
            {
                Text = "--",
                FontSize = 15.5,
                FontWeight = FontWeights.SemiBold,
                Foreground = TextPrimary,
                TextTrimming = TextTrimming.CharacterEllipsis,
                Margin = new Thickness(0, 6, 0, 3)
            };
            subText = new TextBlock
            {
                Text = "--",
                FontSize = 11,
                Foreground = TextMuted,
                TextTrimming = TextTrimming.CharacterEllipsis
            };
            sp.Children.Add(valueText);
            sp.Children.Add(subText);
            card.Child = sp;
            return card;
        }

        #endregion

        #region Tab 2: Optimization Catalog

        private Grid BuildCatalogTab()
        {
            Grid root = new Grid { Margin = new Thickness(24, 16, 24, 16) };
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

            // Filter pills + search bar
            Grid toolbar = new Grid { Margin = new Thickness(0, 0, 0, 10) };
            toolbar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            toolbar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            toolbar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            StackPanel filterPanel = new StackPanel { Orientation = Orientation.Horizontal };
            string[] filters = new string[] { "All", "Tier 1 (Safe)", "Tier 2 (Optional)", "Applied", "Stock/Drifted" };
            for (int i = 0; i < filters.Length; i++)
            {
                string fName = filters[i];
                Button fBtn = CreateStyledButton(fName, BgCard, TextMuted, BorderBrushDark);
                fBtn.Padding = new Thickness(10, 6, 10, 6);
                fBtn.Margin = new Thickness(0, 0, 6, 0);
                fBtn.Click += delegate(object s, RoutedEventArgs e)
                {
                    _catalogFilter = fName;
                    UpdateFilterButtonsVisual();
                    RenderCatalogList();
                };
                _filterButtons[fName] = fBtn;
                filterPanel.Children.Add(fBtn);
            }
            UpdateFilterButtonsVisual();
            Grid.SetColumn(filterPanel, 0);

            _searchBox = CreateDarkTextBox("Search tweaks...");
            _searchBox.Margin = new Thickness(10, 0, 10, 0);
            _searchBox.VerticalAlignment = VerticalAlignment.Center;
            _searchBox.TextChanged += delegate(object s, TextChangedEventArgs e)
            {
                RenderCatalogList();
            };
            Grid.SetColumn(_searchBox, 1);

            StackPanel rightActions = new StackPanel { Orientation = Orientation.Horizontal };
            Button refreshBtn = CreateStyledButton("Refresh", BgCard, TextPrimary, BorderBrushDark);
            refreshBtn.Margin = new Thickness(0, 0, 8, 0);
            refreshBtn.Click += delegate(object s, RoutedEventArgs e)
            {
                RefreshCatalogAndStatusesAsync("Re-checking all catalog tweaks...");
            };
            Button applyT1Btn = CreateStyledButton("Apply All Tier 1", AccentGreen, Brushes.White, AccentGreen);
            applyT1Btn.Click += delegate(object s, RoutedEventArgs e)
            {
                ApplyTier1BaselineAsync();
            };
            rightActions.Children.Add(refreshBtn);
            rightActions.Children.Add(applyT1Btn);
            Grid.SetColumn(rightActions, 2);

            toolbar.Children.Add(filterPanel);
            toolbar.Children.Add(_searchBox);
            toolbar.Children.Add(rightActions);
            Grid.SetRow(toolbar, 0);
            root.Children.Add(toolbar);

            _catalogCountLabel = new TextBlock
            {
                Text = "Loading tweaks...",
                FontSize = 11.5,
                Foreground = TextMuted,
                Margin = new Thickness(0, 0, 0, 10)
            };
            Grid.SetRow(_catalogCountLabel, 1);
            root.Children.Add(_catalogCountLabel);

            ScrollViewer scroll = CreateDarkScrollViewer();
            _catalogListPanel = new StackPanel();
            scroll.Content = _catalogListPanel;
            Grid.SetRow(scroll, 2);
            root.Children.Add(scroll);

            return root;
        }

        private void UpdateFilterButtonsVisual()
        {
            foreach (KeyValuePair<string, Button> kvp in _filterButtons)
            {
                bool active = string.Equals(kvp.Key, _catalogFilter, StringComparison.OrdinalIgnoreCase);
                kvp.Value.Background = active ? BadgeBlueBg : BgCard;
                kvp.Value.BorderBrush = active ? AccentBlue : BorderBrushDark;
                kvp.Value.Foreground = active ? AccentBlue : TextMuted;
            }
        }

        private void RenderCatalogList()
        {
            if (_catalogListPanel == null)
            {
                return;
            }

            _catalogListPanel.Children.Clear();
            string query = (_searchBox != null ? _searchBox.Text : string.Empty).Trim();
            int shown = 0;
            int total = (_catalog != null && _catalog.Tweaks != null) ? _catalog.Tweaks.Count : 0;

            if (_catalog != null && _catalog.Tweaks != null)
            {
                for (int i = 0; i < _catalog.Tweaks.Count; i++)
                {
                    TweakDefinition def = _catalog.Tweaks[i];
                    if (def == null)
                    {
                        continue;
                    }

                    TweakStatusResult status;
                    if (!_statuses.TryGetValue(def.Id ?? string.Empty, out status))
                    {
                        status = new TweakStatusResult
                        {
                            TweakId = def.Id,
                            State = TweakState.Stock,
                            Details = "Checking..."
                        };
                    }

                    if (!MatchesCatalogFilter(def, status, _catalogFilter))
                    {
                        continue;
                    }

                    if (!string.IsNullOrEmpty(query) && !MatchesSearch(def, query))
                    {
                        continue;
                    }

                    _catalogListPanel.Children.Add(BuildTweakCard(def, status));
                    shown++;
                }
            }

            _catalogCountLabel.Text = string.Format("Showing {0} of {1} tweaks", shown, total);
        }

        private static bool MatchesCatalogFilter(TweakDefinition def, TweakStatusResult status, string filter)
        {
            if (string.Equals(filter, "Tier 1 (Safe)", StringComparison.OrdinalIgnoreCase))
            {
                return def.Tier == 1;
            }
            if (string.Equals(filter, "Tier 2 (Optional)", StringComparison.OrdinalIgnoreCase))
            {
                return def.Tier == 2;
            }
            if (string.Equals(filter, "Applied", StringComparison.OrdinalIgnoreCase))
            {
                return status.State == TweakState.Applied;
            }
            if (string.Equals(filter, "Stock/Drifted", StringComparison.OrdinalIgnoreCase))
            {
                return status.State == TweakState.Stock || status.State == TweakState.Partial;
            }
            return true;
        }

        private static bool MatchesSearch(TweakDefinition def, string query)
        {
            return ContainsIgnoreCase(def.Name, query) ||
                   ContainsIgnoreCase(def.Id, query) ||
                   ContainsIgnoreCase(def.Category, query) ||
                   ContainsIgnoreCase(def.Description, query);
        }

        private Border BuildTweakCard(TweakDefinition def, TweakStatusResult status)
        {
            Border card = CreateCardBorder(new Thickness(16));
            card.Margin = new Thickness(0, 0, 0, 10);

            Grid grid = new Grid();
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(180) });

            StackPanel left = new StackPanel { Margin = new Thickness(0, 0, 16, 0) };

            // Top row: Name + badges
            WrapPanel topRow = new WrapPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 6) };
            TextBlock nameTxt = new TextBlock
            {
                Text = def.Name,
                FontSize = 14,
                FontWeight = FontWeights.SemiBold,
                Foreground = TextPrimary,
                Margin = new Thickness(0, 0, 10, 2),
                VerticalAlignment = VerticalAlignment.Center
            };
            topRow.Children.Add(nameTxt);

            Border tierBadge = CreateBadgeBorder(
                def.Tier == 1 ? "TIER 1 SAFE" : "TIER 2 OPTIONAL",
                def.Tier == 1 ? BadgeBlueBg : BadgeAmberBg,
                def.Tier == 1 ? AccentBlue : AccentAmber);
            tierBadge.Margin = new Thickness(0, 0, 6, 2);
            topRow.Children.Add(tierBadge);

            bool isLowRisk = string.Equals(def.Risk, "Low", StringComparison.OrdinalIgnoreCase);
            Border riskBadge = CreateBadgeBorder(
                "RISK: " + (def.Risk ?? "Low").ToUpperInvariant(),
                isLowRisk ? BadgeNeutralBg : BadgeAmberBg,
                isLowRisk ? TextMuted : AccentAmber);
            riskBadge.Margin = new Thickness(0, 0, 6, 2);
            topRow.Children.Add(riskBadge);

            if (!string.IsNullOrEmpty(def.Category))
            {
                Border catBadge = CreateBadgeBorder(def.Category.ToUpperInvariant(), BadgeNeutralBg, TextMuted);
                catBadge.Margin = new Thickness(0, 0, 6, 2);
                topRow.Children.Add(catBadge);
            }

            if (def.RequiresReboot)
            {
                Border rebootBadge = CreateBadgeBorder("REBOOT", BadgeAmberBg, AccentAmber);
                rebootBadge.Margin = new Thickness(0, 0, 6, 2);
                topRow.Children.Add(rebootBadge);
            }

            Border statusBadge = CreateTweakStateBadge(status.State);
            statusBadge.Margin = new Thickness(0, 0, 0, 2);
            topRow.Children.Add(statusBadge);

            left.Children.Add(topRow);

            // Description
            left.Children.Add(new TextBlock
            {
                Text = def.Description ?? string.Empty,
                FontSize = 12.5,
                Foreground = TextPrimary,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 0, 0, 5)
            });

            // Home SL / Trade-off note
            string homeNote = def.HomeEffective ? "Home SL Verified" : "Pro/Policy Note";
            left.Children.Add(new TextBlock
            {
                Text = string.Format("{0} \u00B7 Trade-off: {1}", homeNote, def.TradeOffNote ?? "None"),
                FontSize = 11.5,
                Foreground = TextMuted,
                FontStyle = FontStyles.Italic,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 0, 0, 4)
            });

            // Live status details
            left.Children.Add(new TextBlock
            {
                Text = status.Details ?? string.Empty,
                FontSize = 11,
                FontFamily = new FontFamily("Consolas"),
                Foreground = TextSubtle,
                TextWrapping = TextWrapping.Wrap
            });

            Grid.SetColumn(left, 0);
            grid.Children.Add(left);

            // Right actions
            StackPanel right = new StackPanel
            {
                VerticalAlignment = VerticalAlignment.Center,
                HorizontalAlignment = HorizontalAlignment.Right
            };

            Button applyBtn = CreateStyledButton("Apply", AccentBlue, Brushes.White, AccentBlue);
            applyBtn.Width = 148;
            applyBtn.Margin = new Thickness(0, 0, 0, 8);
            applyBtn.IsEnabled = (status.State != TweakState.Applied && status.State != TweakState.Unsupported);

            Button revertBtn = CreateStyledButton("Revert", BgCardHover, TextPrimary, BorderBrushDark);
            revertBtn.Width = 148;
            revertBtn.IsEnabled = (status.State == TweakState.Applied || status.State == TweakState.Partial);

            TweakDefinition capturedDef = def;
            applyBtn.Click += delegate(object s, RoutedEventArgs e)
            {
                RunSingleTweakActionAsync(capturedDef, true);
            };
            revertBtn.Click += delegate(object s, RoutedEventArgs e)
            {
                RunSingleTweakActionAsync(capturedDef, false);
            };

            right.Children.Add(applyBtn);
            right.Children.Add(revertBtn);
            Grid.SetColumn(right, 1);
            grid.Children.Add(right);

            card.Child = grid;
            return card;
        }

        private Border CreateTweakStateBadge(TweakState state)
        {
            if (state == TweakState.Applied)
            {
                return CreateBadgeBorder("APPLIED", BadgeGreenBg, AccentGreen);
            }
            if (state == TweakState.Partial)
            {
                return CreateBadgeBorder("PARTIAL", BadgeAmberBg, AccentAmber);
            }
            if (state == TweakState.Error || state == TweakState.Unsupported)
            {
                return CreateBadgeBorder(state.ToString().ToUpperInvariant(), BadgeRedBg, AccentRed);
            }
            return CreateBadgeBorder("STOCK", BadgeNeutralBg, TextMuted);
        }

        #endregion

        #region Tab 3: 8 GB RAM & SSHD Toolkit

        private Grid BuildToolkitTab()
        {
            Grid wrapper = new Grid();
            ScrollViewer scroll = CreateDarkScrollViewer();
            StackPanel content = new StackPanel { Margin = new Thickness(24, 18, 24, 24) };

            // 1. System Health Summary + RAM actions
            Border healthCard = CreateCardBorder(new Thickness(18));
            healthCard.Margin = new Thickness(0, 0, 0, 16);
            StackPanel healthStack = new StackPanel();
            healthStack.Children.Add(CreateSectionTitle("8 GB RAM & ST1000LX015 SSHD Health"));

            UniformGrid healthGrid = new UniformGrid { Columns = 4, Rows = 1, Margin = new Thickness(0, 12, 0, 14) };
            healthGrid.Children.Add(CreateMiniMetric("Pagefile", out _tkPagefileVal));
            healthGrid.Children.Add(CreateMiniMetric("Memory Compression", out _tkMemCompVal));
            healthGrid.Children.Add(CreateMiniMetric("NTFS LastAccess", out _tkLastAccessVal));
            healthGrid.Children.Add(CreateMiniMetric("svchost.exe Count", out _tkSvchostVal));
            healthStack.Children.Add(healthGrid);

            StackPanel ramBtnRow = new StackPanel { Orientation = Orientation.Horizontal };
            Button purgeBtn = CreateStyledButton("Purge Standby RAM", AccentBlue, Brushes.White, AccentBlue);
            purgeBtn.Margin = new Thickness(0, 0, 10, 0);
            purgeBtn.Click += delegate(object s, RoutedEventArgs e) { PurgeStandbyRamAsync(); };

            Button trimBtn = CreateStyledButton("Trim Idle Background Apps", BgCardHover, TextPrimary, BorderBrushDark);
            trimBtn.Margin = new Thickness(0, 0, 10, 0);
            trimBtn.Click += delegate(object s, RoutedEventArgs e) { TrimBackgroundAppsAsync(); };

            Button refreshHealthBtn = CreateStyledButton("Refresh Health", BgCardHover, TextPrimary, BorderBrushDark);
            refreshHealthBtn.Click += delegate(object s, RoutedEventArgs e) { RefreshToolkitHealthAsync(); };

            ramBtnRow.Children.Add(purgeBtn);
            ramBtnRow.Children.Add(trimBtn);
            ramBtnRow.Children.Add(refreshHealthBtn);
            healthStack.Children.Add(ramBtnRow);
            healthCard.Child = healthStack;
            content.Children.Add(healthCard);

            // 2. Defender Game-Folder Exclusions
            Border defCard = CreateCardBorder(new Thickness(18));
            defCard.Margin = new Thickness(0, 0, 0, 16);
            StackPanel defStack = new StackPanel();

            Grid defHdr = new Grid { Margin = new Thickness(0, 0, 0, 6) };
            defHdr.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            defHdr.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            defHdr.Children.Add(CreateSectionTitle("Windows Defender Game-Folder Exclusions"));

            StackPanel defActions = new StackPanel { Orientation = Orientation.Horizontal };
            Button browseFolderBtn = CreateStyledButton("Browse Folder...", AccentBlue, Brushes.White, AccentBlue);
            browseFolderBtn.Margin = new Thickness(0, 0, 8, 0);
            browseFolderBtn.Click += OnBrowseDefenderFolderClick;
            Button refreshDefBtn = CreateStyledButton("Rescan", BgCardHover, TextPrimary, BorderBrushDark);
            refreshDefBtn.Click += delegate(object s, RoutedEventArgs e) { RefreshDefenderFoldersAsync(); };
            defActions.Children.Add(browseFolderBtn);
            defActions.Children.Add(refreshDefBtn);
            Grid.SetColumn(defActions, 1);
            defHdr.Children.Add(defActions);
            defStack.Children.Add(defHdr);

            defStack.Children.Add(new TextBlock
            {
                Text = "Eliminates real-time AV scan stutter during SSHD game asset streaming while keeping Windows Defender fully active.",
                FontSize = 12,
                Foreground = TextMuted,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 0, 0, 10)
            });

            Border defCtrlBox = new Border
            {
                Background = BgCardHover,
                BorderBrush = BorderBrushDark,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(6),
                Padding = new Thickness(12, 10, 12, 10),
                Margin = new Thickness(0, 0, 0, 12)
            };
            StackPanel defCtrlStack = new StackPanel();
            _defenderStatusLabel = new TextBlock
            {
                Text = "Checking Windows Defender status...",
                FontSize = 12,
                FontWeight = FontWeights.SemiBold,
                Foreground = TextPrimary,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 0, 0, 4)
            };
            defCtrlStack.Children.Add(_defenderStatusLabel);

            defCtrlStack.Children.Add(new TextBlock
            {
                Text = "Windows Tamper Protection requires toggling Real-Time Protection manually in Windows Security (Windows auto-resumes it automatically later or on reboot).",
                FontSize = 11,
                Foreground = TextMuted,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 0, 0, 8)
            });

            StackPanel defCtrlBtns = new StackPanel { Orientation = Orientation.Horizontal };
            Button openWinSecBtn = CreateStyledButton("Pause/Resume in Windows Security...", AccentAmber, Brushes.Black, AccentAmber);
            openWinSecBtn.Margin = new Thickness(0, 0, 8, 0);
            openWinSecBtn.Click += delegate(object s, RoutedEventArgs e)
            {
                string msg;
                bool ok = SystemToolkit.OpenDefenderThreatSettings(out msg);
                SetStatus(msg, ok ? StatusKind.Success : StatusKind.Error);
                RefreshAuditLog();
            };

            Button lowImpactScanBtn = CreateStyledButton("Low-Impact Scans (10%)", AccentBlue, Brushes.White, AccentBlue);
            lowImpactScanBtn.Margin = new Thickness(0, 0, 8, 0);
            lowImpactScanBtn.Click += delegate(object s, RoutedEventArgs e)
            {
                ApplyDefenderScanModeAsync(true);
            };

            Button stockScanBtn = CreateStyledButton("Restore Scan Defaults", BgCard, TextPrimary, BorderBrushDark);
            stockScanBtn.Click += delegate(object s, RoutedEventArgs e)
            {
                ApplyDefenderScanModeAsync(false);
            };

            defCtrlBtns.Children.Add(openWinSecBtn);
            defCtrlBtns.Children.Add(lowImpactScanBtn);
            defCtrlBtns.Children.Add(stockScanBtn);
            defCtrlStack.Children.Add(defCtrlBtns);
            defCtrlBox.Child = defCtrlStack;
            defStack.Children.Add(defCtrlBox);

            _defenderListPanel = new StackPanel();
            defStack.Children.Add(_defenderListPanel);
            defCard.Child = defStack;
            content.Children.Add(defCard);

            // 3. Bloat AppX & OneDrive Debloater
            Border bloatCard = CreateCardBorder(new Thickness(18));
            StackPanel bloatStack = new StackPanel();

            Grid bloatHdr = new Grid { Margin = new Thickness(0, 0, 0, 6) };
            bloatHdr.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            bloatHdr.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            bloatHdr.Children.Add(CreateSectionTitle("Safe Bloat AppX & OneDrive Debloater"));

            StackPanel bloatActions = new StackPanel { Orientation = Orientation.Horizontal };
            Button scanBloatBtn = CreateStyledButton("Scan Installed Apps", BgCardHover, TextPrimary, BorderBrushDark);
            scanBloatBtn.Margin = new Thickness(0, 0, 8, 0);
            scanBloatBtn.Click += delegate(object s, RoutedEventArgs e) { ScanBloatAppsAsync(); };

            Button removeSelectedBtn = CreateStyledButton("Uninstall Selected Bloat", AccentAmber, Brushes.Black, AccentAmber);
            removeSelectedBtn.FontWeight = FontWeights.SemiBold;
            removeSelectedBtn.Margin = new Thickness(0, 0, 8, 0);
            removeSelectedBtn.Click += delegate(object s, RoutedEventArgs e) { UninstallSelectedBloatAsync(); };

            Button removeOneDriveBtn = CreateStyledButton("Uninstall OneDrive", AccentRed, Brushes.White, AccentRed);
            removeOneDriveBtn.Click += delegate(object s, RoutedEventArgs e) { UninstallOneDriveAsync(); };

            bloatActions.Children.Add(scanBloatBtn);
            bloatActions.Children.Add(removeSelectedBtn);
            bloatActions.Children.Add(removeOneDriveBtn);
            Grid.SetColumn(bloatActions, 1);
            bloatHdr.Children.Add(bloatActions);
            bloatStack.Children.Add(bloatHdr);

            _bloatCountLabel = new TextBlock
            {
                Text = "Click 'Scan Installed Apps' to list non-protected Store/AppX packages. Protected apps (Store, Xbox Identity, Game Bar, NVIDIA Control Panel, WhatsApp, VS Code) are hidden and blocked.",
                FontSize = 12,
                Foreground = TextMuted,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 0, 0, 12)
            };
            bloatStack.Children.Add(_bloatCountLabel);

            Border bloatBox = new Border
            {
                Background = BgInput,
                BorderBrush = BorderBrushDark,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(6),
                MaxHeight = 260,
                Padding = new Thickness(8)
            };
            ScrollViewer bloatScroll = CreateDarkScrollViewer();
            _bloatListPanel = new StackPanel();
            bloatScroll.Content = _bloatListPanel;
            bloatBox.Child = bloatScroll;
            bloatStack.Children.Add(bloatBox);

            bloatCard.Child = bloatStack;
            content.Children.Add(bloatCard);

            scroll.Content = content;
            wrapper.Children.Add(scroll);
            return wrapper;
        }

        private Border CreateMiniMetric(string label, out TextBlock valBlock)
        {
            Border b = new Border
            {
                Background = BgInput,
                BorderBrush = BorderBrushDark,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(6),
                Padding = new Thickness(10, 8, 10, 8),
                Margin = new Thickness(0, 0, 8, 0)
            };
            StackPanel sp = new StackPanel();
            sp.Children.Add(new TextBlock { Text = label, FontSize = 11, Foreground = TextMuted });
            valBlock = new TextBlock
            {
                Text = "--",
                FontSize = 13,
                FontWeight = FontWeights.SemiBold,
                Foreground = TextPrimary,
                TextTrimming = TextTrimming.CharacterEllipsis,
                Margin = new Thickness(0, 3, 0, 0)
            };
            sp.Children.Add(valBlock);
            b.Child = sp;
            return b;
        }

        #endregion

        #region Tab 4: Auto Game Mode & Optimus

        private Grid BuildGameModeTab()
        {
            Grid wrapper = new Grid();
            ScrollViewer scroll = CreateDarkScrollViewer();
            StackPanel content = new StackPanel { Margin = new Thickness(24, 18, 24, 24) };

            // Tier 3 Auto Game Mode settings
            Border gmCard = CreateCardBorder(new Thickness(18));
            gmCard.Margin = new Thickness(0, 0, 0, 16);
            StackPanel gmStack = new StackPanel();

            Grid gmHdr = new Grid { Margin = new Thickness(0, 0, 0, 8) };
            gmHdr.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            gmHdr.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            gmHdr.Children.Add(CreateSectionTitle("Tier 3 Auto Game Mode & Tray Watcher"));
            _trayStatusLabel = new TextBlock
            {
                Text = "Tray Status: Checking...",
                FontSize = 12,
                FontWeight = FontWeights.SemiBold,
                Foreground = TextMuted,
                VerticalAlignment = VerticalAlignment.Center
            };
            Grid.SetColumn(_trayStatusLabel, 1);
            gmHdr.Children.Add(_trayStatusLabel);
            gmStack.Children.Add(gmHdr);

            _chkAutoGameMode = CreateDarkCheckBox("Auto Game Mode Enabled (switch to WinTune Gaming AC & High Priority when a monitored game runs on AC)");
            _chkAutoStandby = CreateDarkCheckBox("Smart Standby Pre-Trim (<1800 MB free RAM & >1200 MB standby, max once per 15 min)");
            _chkAutoSysMain = CreateDarkCheckBox("Pause SysMain Only In-Game (resumes automatically when the game exits)");
            _chkAutoDefenderGameMode = CreateDarkCheckBox("Reduce Windows Defender Impact In-Game (temporarily exclude active game .exe & cap scan CPU at 5%, restored on exit)");
            _chkThermalSafe = CreateDarkCheckBox("Thermal-Safe i5-8300H Boost (avoid aggressive 100% idle floor & respect battery thermal limits)");

            _chkAutoGameMode.IsChecked = _config.AutoGameModeEnabled;
            _chkAutoStandby.IsChecked = _config.AutoStandbyTrimEnabled;
            _chkAutoSysMain.IsChecked = _config.AutoPauseSysMain;
            _chkAutoDefenderGameMode.IsChecked = _config.AutoDefenderGameModeEnabled;
            _chkThermalSafe.IsChecked = _config.ThermalSafeBoostLimit;

            gmStack.Children.Add(_chkAutoGameMode);
            gmStack.Children.Add(_chkAutoStandby);
            gmStack.Children.Add(_chkAutoSysMain);
            gmStack.Children.Add(_chkAutoDefenderGameMode);
            gmStack.Children.Add(_chkThermalSafe);

            StackPanel gmBtns = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 14, 0, 0) };
            Button saveGmBtn = CreateStyledButton("Save & Apply Tray Settings", AccentBlue, Brushes.White, AccentBlue);
            saveGmBtn.Margin = new Thickness(0, 0, 10, 0);
            saveGmBtn.Click += delegate(object s, RoutedEventArgs e)
            {
                SaveGameModeSettings();
            };

            Button launchTrayBtn = CreateStyledButton("Launch/Restart Tray Watcher", AccentGreen, Brushes.White, AccentGreen);
            launchTrayBtn.Click += delegate(object s, RoutedEventArgs e)
            {
                LaunchOrRestartTrayWatcherAsync();
            };

            gmBtns.Children.Add(saveGmBtn);
            gmBtns.Children.Add(launchTrayBtn);
            gmStack.Children.Add(gmBtns);
            gmCard.Child = gmStack;
            content.Children.Add(gmCard);

            // Installed Games & Optimus GTX 1050 Ti Overrides
            Border gamesCard = CreateCardBorder(new Thickness(18));
            StackPanel gamesStack = new StackPanel();

            Grid gamesHdr = new Grid { Margin = new Thickness(0, 0, 0, 6) };
            gamesHdr.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            gamesHdr.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            gamesHdr.Children.Add(CreateSectionTitle("Installed Games \u2014 Auto Game Mode & GTX 1050 Ti Optimus"));

            StackPanel gameBtns = new StackPanel { Orientation = Orientation.Horizontal };
            Button scanGamesBtn = CreateStyledButton("Scan Installed Games", AccentBlue, Brushes.White, AccentBlue);
            scanGamesBtn.Margin = new Thickness(0, 0, 8, 0);
            scanGamesBtn.Click += delegate(object s, RoutedEventArgs e) { ScanInstalledGamesAsync(); };

            Button addGameExeBtn = CreateStyledButton("Add Game .exe...", BgCardHover, TextPrimary, BorderBrushDark);
            addGameExeBtn.Click += OnAddGameExeClick;

            gameBtns.Children.Add(scanGamesBtn);
            gameBtns.Children.Add(addGameExeBtn);
            Grid.SetColumn(gameBtns, 1);
            gamesHdr.Children.Add(gameBtns);
            gamesStack.Children.Add(gamesHdr);

            _gamesCountLabel = new TextBlock
            {
                Text = "Click 'Scan Installed Games' to detect games in Steam / Riot libraries and manage Monitor & UserGpuPreferences (GpuPreference=2).",
                FontSize = 12,
                Foreground = TextMuted,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 0, 0, 12)
            };
            gamesStack.Children.Add(_gamesCountLabel);

            _gamesListPanel = new StackPanel();
            gamesStack.Children.Add(_gamesListPanel);
            gamesCard.Child = gamesStack;
            content.Children.Add(gamesCard);

            scroll.Content = content;
            wrapper.Children.Add(scroll);
            return wrapper;
        }

        #endregion

        #region Tab 5: Safety & Recovery

        private Grid BuildSafetyTab()
        {
            Grid root = new Grid { Margin = new Thickness(24, 18, 24, 18) };
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

            // Top card: Baseline & Recovery
            Border recCard = CreateCardBorder(new Thickness(18));
            recCard.Margin = new Thickness(0, 0, 0, 14);
            StackPanel recStack = new StackPanel();
            recStack.Children.Add(CreateSectionTitle("Baseline Snapshot, System Restore & Disaster Recovery"));

            Grid infoGrid = new Grid { Margin = new Thickness(0, 10, 0, 14) };
            infoGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            infoGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            infoGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            infoGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

            Border b1 = CreateMiniMetric("System Restore Status", out _recSysRestoreVal);
            b1.Margin = new Thickness(0, 0, 10, 8);
            Grid.SetRow(b1, 0); Grid.SetColumn(b1, 0);

            Border b2 = CreateMiniMetric("baseline.json Snapshot", out _recBaselineInfoVal);
            b2.Margin = new Thickness(0, 0, 0, 8);
            Grid.SetRow(b2, 0); Grid.SetColumn(b2, 1);

            Border b3 = CreateMiniMetric("Registry Export (baseline-registry.reg)", out _recRegExportPathVal);
            b3.Margin = new Thickness(0, 0, 10, 0);
            Grid.SetRow(b3, 1); Grid.SetColumn(b3, 0);

            Border b4 = CreateMiniMetric("Offline Script (Restore-Defaults.ps1)", out _recScriptPathVal);
            b4.Margin = new Thickness(0, 0, 0, 0);
            Grid.SetRow(b4, 1); Grid.SetColumn(b4, 1);

            infoGrid.Children.Add(b1);
            infoGrid.Children.Add(b2);
            infoGrid.Children.Add(b3);
            infoGrid.Children.Add(b4);
            recStack.Children.Add(infoGrid);

            StackPanel btnRow = new StackPanel { Orientation = Orientation.Horizontal };
            Button createSnapBtn = CreateStyledButton("Create Baseline Snapshot Now", AccentBlue, Brushes.White, AccentBlue);
            createSnapBtn.Margin = new Thickness(0, 0, 10, 0);
            createSnapBtn.Click += delegate(object s, RoutedEventArgs e) { CreateBaselineSnapshotAsync(); };

            Button restoreAllBtn = CreateStyledButton("1-Click Restore Stock Windows", AccentRed, Brushes.White, AccentRed);
            restoreAllBtn.FontWeight = FontWeights.SemiBold;
            restoreAllBtn.Margin = new Thickness(0, 0, 10, 0);
            restoreAllBtn.Click += delegate(object s, RoutedEventArgs e) { RestoreAllStockWithConfirm(); };

            Button exportZipBtn = CreateStyledButton("Export Diagnostics ZIP", BgCardHover, TextPrimary, BorderBrushDark);
            exportZipBtn.Margin = new Thickness(0, 0, 10, 0);
            exportZipBtn.Click += delegate(object s, RoutedEventArgs e) { ExportDiagnosticsAsync(); };

            Button openDataBtn = CreateStyledButton("Open Backup Folder", BgCardHover, TextPrimary, BorderBrushDark);
            openDataBtn.Click += delegate(object s, RoutedEventArgs e)
            {
                try
                {
                    if (!Directory.Exists(AuditLogger.DataDir))
                    {
                        Directory.CreateDirectory(AuditLogger.DataDir);
                    }
                    Process.Start("explorer.exe", AuditLogger.DataDir);
                }
                catch (Exception ex)
                {
                    SetStatus("Could not open folder: " + ex.Message, StatusKind.Error);
                }
            };

            btnRow.Children.Add(createSnapBtn);
            btnRow.Children.Add(restoreAllBtn);
            btnRow.Children.Add(exportZipBtn);
            btnRow.Children.Add(openDataBtn);
            recStack.Children.Add(btnRow);
            recCard.Child = recStack;
            Grid.SetRow(recCard, 0);
            root.Children.Add(recCard);

            // Bottom card: Live Audit Log viewer
            Border logCard = CreateCardBorder(new Thickness(16));
            Grid logGrid = new Grid();
            logGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            logGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

            Grid logHdr = new Grid { Margin = new Thickness(0, 0, 0, 10) };
            logHdr.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            logHdr.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            logHdr.Children.Add(CreateSectionTitle("Live Audit Log (audit.jsonl)"));

            Button refreshLogBtn = CreateStyledButton("Refresh", BgCardHover, TextPrimary, BorderBrushDark);
            refreshLogBtn.Click += delegate(object s, RoutedEventArgs e) { RefreshAuditLog(); };
            Grid.SetColumn(refreshLogBtn, 1);
            logHdr.Children.Add(refreshLogBtn);
            Grid.SetRow(logHdr, 0);
            logGrid.Children.Add(logHdr);

            _auditLogBox = new TextBox
            {
                IsReadOnly = true,
                AcceptsReturn = true,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
                Background = BgInput,
                Foreground = TextPrimary,
                BorderBrush = BorderBrushDark,
                BorderThickness = new Thickness(1),
                Padding = new Thickness(10),
                FontFamily = new FontFamily("Consolas"),
                FontSize = 11.5,
                TextWrapping = TextWrapping.NoWrap
            };
            Grid.SetRow(_auditLogBox, 1);
            logGrid.Children.Add(_auditLogBox);

            logCard.Child = logGrid;
            Grid.SetRow(logCard, 1);
            root.Children.Add(logCard);

            return root;
        }

        #endregion

        #region Async Telemetry & Operations

        private void StartTelemetryLoop()
        {
            _telemetryTimer = new DispatcherTimer();
            _telemetryTimer.Interval = TimeSpan.FromSeconds(2);
            _telemetryTimer.Tick += delegate(object s, EventArgs e)
            {
                PollTelemetryAsync();
            };
            _telemetryTimer.Start();
            PollTelemetryAsync();
        }

        private void PollTelemetryAsync()
        {
            if (Interlocked.CompareExchange(ref _telemetryBusy, 1, 0) != 0)
            {
                return;
            }

            ThreadPool.QueueUserWorkItem(delegate(object state)
            {
                try
                {
                    TelemetrySnapshot snap = SystemToolkit.GetLiveTelemetry();
                    Dispatcher.BeginInvoke(new Action(delegate
                    {
                        ApplyTelemetrySnapshot(snap);
                    }));
                }
                catch
                {
                }
                finally
                {
                    Interlocked.Exchange(ref _telemetryBusy, 0);
                }
            });
        }

        private void ApplyTelemetrySnapshot(TelemetrySnapshot snap)
        {
            if (snap == null)
            {
                return;
            }

            _valCpu.Text = string.Format("{0:0.0}%", snap.CpuLoadPercent);
            _barCpu.Value = ClampPercent(snap.CpuLoadPercent);

            long usedRam = snap.TotalRamMB - snap.AvailableRamMB;
            if (usedRam < 0) usedRam = 0;
            double totalGb = snap.TotalRamMB / 1024.0;
            _valRam.Text = string.Format("{0} MB / {1:0.0} GB", usedRam, totalGb);
            _subRam.Text = string.Format("Avail: {0} MB  \u00B7  Standby: {1} MB", snap.AvailableRamMB, snap.StandbyRamMB);
            if (snap.TotalRamMB > 0)
            {
                _barRamUsed.Value = ClampPercent((usedRam * 100.0) / snap.TotalRamMB);
                _barRamStandby.Value = ClampPercent((snap.StandbyRamMB * 100.0) / snap.TotalRamMB);
            }

            _valDisk.Text = string.Format("{0:0.0}%", snap.DiskActivePercent);
            _barDisk.Value = ClampPercent(snap.DiskActivePercent);

            _valPower.Text = snap.IsAcPower ? "AC Plugged In" : string.Format("Battery ({0}%)", snap.BatteryPercent);
            _valPower.Foreground = snap.IsAcPower ? AccentGreen : AccentAmber;
            _subPower.Text = snap.IsAcPower
                ? string.Format("Battery: {0}% (AC Gaming Ready)", snap.BatteryPercent)
                : "On DC Battery (Thermal-Safe Mode)";

            _valPowerPlan.Text = string.IsNullOrEmpty(snap.ActivePowerPlanName) ? "Unknown" : snap.ActivePowerPlanName;
            _subPowerPlan.Text = string.IsNullOrEmpty(snap.ActivePowerPlanGuid) ? "--" : snap.ActivePowerPlanGuid;

            _valSvchost.Text = string.Format("{0} processes", snap.SvchostCount);
            _subSvchost.Text = snap.SvchostCount <= 45 ? "Merged / Lean" : "Standard Windows Split";

            _valVbs.Text = snap.VbsActive ? "Active (Overhead)" : "Disabled";
            _valVbs.Foreground = snap.VbsActive ? AccentAmber : AccentGreen;
            _subVbs.Text = snap.VbsActive ? "Tier 2 VBS Off can boost FPS" : "Low-latency gaming state";

            _valPagefile.Text = string.IsNullOrEmpty(snap.PagefileInfo) ? "Unknown" : snap.PagefileInfo;
            _subPagefile.Text = "Mem Compression: " + (snap.MemoryCompressionEnabled ? "Enabled" : "Disabled");

            if (_tkSvchostVal != null)
            {
                _tkSvchostVal.Text = snap.SvchostCount.ToString(CultureInfo.InvariantCulture);
            }
            if (_tkPagefileVal != null)
            {
                _tkPagefileVal.Text = snap.PagefileInfo ?? "Unknown";
            }
            if (_tkMemCompVal != null)
            {
                _tkMemCompVal.Text = snap.MemoryCompressionEnabled ? "Enabled" : "Disabled";
            }
        }

        private void RefreshCatalogAndStatusesAsync(string statusBanner)
        {
            SetStatus(statusBanner, StatusKind.Busy);
            ThreadPool.QueueUserWorkItem(delegate(object state)
            {
                try
                {
                    string catPath = Program.ResolveCatalogPath();
                    if (string.IsNullOrEmpty(catPath))
                    {
                        Dispatcher.BeginInvoke(new Action(delegate
                        {
                            SetStatus("catalog.json was not found next to WinTune.exe.", StatusKind.Error);
                        }));
                        return;
                    }

                    TweakCatalog cat = _engine.LoadCatalog(catPath);
                    List<TweakStatusResult> list = _engine.CheckAll(cat);
                    Dictionary<string, TweakStatusResult> map = new Dictionary<string, TweakStatusResult>(StringComparer.OrdinalIgnoreCase);
                    for (int i = 0; i < list.Count; i++)
                    {
                        if (list[i] != null && !string.IsNullOrEmpty(list[i].TweakId))
                        {
                            map[list[i].TweakId] = list[i];
                        }
                    }

                    Dispatcher.BeginInvoke(new Action(delegate
                    {
                        _catalog = cat;
                        _statuses = map;
                        RenderCatalogList();
                        UpdateDashboardCatalogSummary();
                        RefreshSafetyOverview();
                        SetStatus(string.Format("Checked {0} tweaks from catalog.", list.Count), StatusKind.Success);
                    }));
                }
                catch (Exception ex)
                {
                    Dispatcher.BeginInvoke(new Action(delegate
                    {
                        SetStatus("Failed to load catalog: " + ex.Message, StatusKind.Error);
                    }));
                }
            });
        }

        private void UpdateDashboardCatalogSummary()
        {
            if (_dashTweakSummary == null || _catalog == null || _catalog.Tweaks == null)
            {
                return;
            }

            int t1Total = 0;
            int t1Applied = 0;
            int t2Total = 0;
            int t2Applied = 0;

            for (int i = 0; i < _catalog.Tweaks.Count; i++)
            {
                TweakDefinition d = _catalog.Tweaks[i];
                if (d == null) continue;
                TweakStatusResult st;
                bool isApplied = _statuses.TryGetValue(d.Id ?? string.Empty, out st) && st.State == TweakState.Applied;
                if (d.Tier == 1)
                {
                    t1Total++;
                    if (isApplied) t1Applied++;
                }
                else
                {
                    t2Total++;
                    if (isApplied) t2Applied++;
                }
            }

            _dashTweakSummary.Text = string.Format(
                "Tier 1 Safe Baseline: {0} / {1} applied   \u00B7   Tier 2 Optional: {2} / {3} applied.\n" +
                "Automatically creates a Windows System Restore Point and baseline snapshot before modifying any setting.",
                t1Applied, t1Total, t2Applied, t2Total);
        }

        private void ActivatePowerProfileAsync(string profileName)
        {
            SetStatus(string.Format("Activating '{0}' power profile...", profileName), StatusKind.Busy);
            ThreadPool.QueueUserWorkItem(delegate(object state)
            {
                string msg;
                bool ok = SystemToolkit.ActivateProfile(profileName, _config, out msg);
                if (ok)
                {
                    SystemToolkit.SaveConfig(_config);
                }

                Dispatcher.BeginInvoke(new Action(delegate
                {
                    UpdateProfileButtonHighlight();
                    if (_headerProfilePill != null && _config != null)
                    {
                        _headerProfilePill.Text = "Profile: " + _config.ActiveProfile;
                    }
                    SetStatus(msg, ok ? StatusKind.Success : StatusKind.Error);
                    PollTelemetryAsync();
                }));
            });
        }

        private void UpdateProfileButtonHighlight()
        {
            string active = (_config != null ? _config.ActiveProfile : "Balanced") ?? "Balanced";
            ApplyProfileButtonStyle(_btnProfGaming, string.Equals(active, "Gaming", StringComparison.OrdinalIgnoreCase));
            ApplyProfileButtonStyle(_btnProfBalanced, string.Equals(active, "Balanced", StringComparison.OrdinalIgnoreCase));
            ApplyProfileButtonStyle(_btnProfBattery, string.Equals(active, "Battery", StringComparison.OrdinalIgnoreCase));
        }

        private void ApplyProfileButtonStyle(Button btn, bool active)
        {
            if (btn == null) return;
            btn.Background = active ? BadgeBlueBg : BgCardHover;
            btn.BorderBrush = active ? AccentBlue : BorderBrushDark;
            btn.Foreground = active ? AccentBlue : TextPrimary;
        }

        private void ApplyTier1BaselineAsync()
        {
            BeginBatchTask("Applying Safe Tier 1 Baseline...");
            ThreadPool.QueueUserWorkItem(delegate(object state)
            {
                try
                {
                    if (_catalog == null || _catalog.Tweaks == null || _catalog.Tweaks.Count == 0)
                    {
                        string path = Program.ResolveCatalogPath();
                        if (!string.IsNullOrEmpty(path))
                        {
                            _catalog = _engine.LoadCatalog(path);
                        }
                    }

                    int applied = _engine.ApplyTier1Baseline(_catalog, _baseline, delegate(string logMsg)
                    {
                        Dispatcher.BeginInvoke(new Action(delegate
                        {
                            SetStatus(logMsg, StatusKind.Busy);
                        }));
                    });

                    List<TweakStatusResult> list = _engine.CheckAll(_catalog);
                    Dictionary<string, TweakStatusResult> map = ToStatusMap(list);

                    Dispatcher.BeginInvoke(new Action(delegate
                    {
                        _statuses = map;
                        RenderCatalogList();
                        UpdateDashboardCatalogSummary();
                        RefreshSafetyOverview();
                        RefreshAuditLog();
                        SetStatus(string.Format("Safe Tier 1 Baseline complete ({0} tweak(s) newly applied).", applied), StatusKind.Success);
                    }));
                }
                catch (Exception ex)
                {
                    Dispatcher.BeginInvoke(new Action(delegate
                    {
                        SetStatus("Tier 1 Baseline failed: " + ex.Message, StatusKind.Error);
                    }));
                }
                finally
                {
                    EndBatchTask();
                }
            });
        }

        private void RunSingleTweakActionAsync(TweakDefinition def, bool apply)
        {
            string verb = apply ? "Applying" : "Reverting";
            BeginBatchTask(string.Format("{0} '{1}'...", verb, def.Name));

            ThreadPool.QueueUserWorkItem(delegate(object state)
            {
                try
                {
                    string msg;
                    bool ok = apply
                        ? _engine.ApplyTweak(def, _baseline, out msg)
                        : _engine.RevertTweak(def, _baseline, out msg);

                    TweakStatusResult updated = _engine.CheckStatus(def);

                    Dispatcher.BeginInvoke(new Action(delegate
                    {
                        if (!string.IsNullOrEmpty(def.Id))
                        {
                            _statuses[def.Id] = updated;
                        }
                        RenderCatalogList();
                        UpdateDashboardCatalogSummary();
                        RefreshSafetyOverview();
                        RefreshAuditLog();
                        SetStatus(string.Format("{0}: {1}", def.Name, msg), ok ? StatusKind.Success : StatusKind.Warning);
                    }));
                }
                catch (Exception ex)
                {
                    Dispatcher.BeginInvoke(new Action(delegate
                    {
                        SetStatus("Tweak action error: " + ex.Message, StatusKind.Error);
                    }));
                }
                finally
                {
                    EndBatchTask();
                }
            });
        }

        private void PurgeStandbyRamAsync()
        {
            SetStatus("Purging Windows standby memory list...", StatusKind.Busy);
            ThreadPool.QueueUserWorkItem(delegate(object state)
            {
                string detail;
                bool ok = SystemToolkit.PurgeStandbyList(out detail);
                Dispatcher.BeginInvoke(new Action(delegate
                {
                    SetStatus(detail, ok ? StatusKind.Success : StatusKind.Error);
                    PollTelemetryAsync();
                    RefreshAuditLog();
                }));
            });
        }

        private void TrimBackgroundAppsAsync()
        {
            SetStatus("Trimming idle background helper working sets...", StatusKind.Busy);
            ThreadPool.QueueUserWorkItem(delegate(object state)
            {
                long freedMb;
                int count = SystemToolkit.TrimIdleBackgroundProcesses(out freedMb);
                Dispatcher.BeginInvoke(new Action(delegate
                {
                    SetStatus(string.Format("Trimmed {0} idle background process(es), +{1} MB freed.", count, freedMb), StatusKind.Success);
                    PollTelemetryAsync();
                    RefreshAuditLog();
                }));
            });
        }

        private void RefreshToolkitHealthAsync()
        {
            ThreadPool.QueueUserWorkItem(delegate(object state)
            {
                TelemetrySnapshot snap = SystemToolkit.GetLiveTelemetry();
                string lastAccess = QueryNtfsLastAccess();

                Dispatcher.BeginInvoke(new Action(delegate
                {
                    if (_tkPagefileVal != null) _tkPagefileVal.Text = snap.PagefileInfo ?? "Unknown";
                    if (_tkMemCompVal != null) _tkMemCompVal.Text = snap.MemoryCompressionEnabled ? "Enabled" : "Disabled";
                    if (_tkLastAccessVal != null) _tkLastAccessVal.Text = lastAccess;
                    if (_tkSvchostVal != null) _tkSvchostVal.Text = snap.SvchostCount.ToString(CultureInfo.InvariantCulture);
                }));
            });
        }

        private static string QueryNtfsLastAccess()
        {
            try
            {
                string fsutil = Path.Combine(Environment.SystemDirectory, "fsutil.exe");
                int exitCode;
                string stdout;
                string stderr;
                if (BaselineManager.RunHiddenProcess(fsutil, "behavior query disablelastaccess", 5000, out exitCode, out stdout, out stderr) &&
                    exitCode == 0 && !string.IsNullOrWhiteSpace(stdout))
                {
                    if (stdout.IndexOf("= 1", StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        return "Disabled (1 - Fast)";
                    }
                    if (stdout.IndexOf("= 2", StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        return "System Managed (2)";
                    }
                    if (stdout.IndexOf("= 0", StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        return "Enabled (0)";
                    }
                    return stdout.Trim();
                }
            }
            catch
            {
            }
            return "Unknown";
        }

        private void RefreshDefenderFoldersAsync()
        {
            ThreadPool.QueueUserWorkItem(delegate(object state)
            {
                DefenderStatusInfo defStatus = SystemToolkit.GetDefenderStatus();
                List<string> detected = SystemToolkit.DetectGameFolders();
                List<string> excluded = SystemToolkit.GetDefenderExclusions();

                HashSet<string> excludedSet = new HashSet<string>(excluded, StringComparer.OrdinalIgnoreCase);
                HashSet<string> mergedSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                List<string> allFolders = new List<string>();

                for (int i = 0; i < excluded.Count; i++)
                {
                    if (mergedSet.Add(excluded[i])) allFolders.Add(excluded[i]);
                }
                for (int i = 0; i < detected.Count; i++)
                {
                    if (mergedSet.Add(detected[i])) allFolders.Add(detected[i]);
                }
                if (_config != null && _config.ExcludedGameFolders != null)
                {
                    for (int i = 0; i < _config.ExcludedGameFolders.Count; i++)
                    {
                        string f = _config.ExcludedGameFolders[i];
                        if (!string.IsNullOrWhiteSpace(f) && mergedSet.Add(f)) allFolders.Add(f);
                    }
                }

                Dispatcher.BeginInvoke(new Action(delegate
                {
                    UpdateDefenderStatusLabel(defStatus);
                    RenderDefenderFolders(allFolders, excludedSet);
                }));
            });
        }

        private void UpdateDefenderStatusLabel(DefenderStatusInfo st)
        {
            if (_defenderStatusLabel == null)
            {
                return;
            }
            if (st == null || !st.QuerySucceeded)
            {
                _defenderStatusLabel.Text = "Windows Defender status unavailable.";
                _defenderStatusLabel.Foreground = TextMuted;
                return;
            }

            string rtText = st.RealtimeEnabled ? "Active" : "Paused (Windows auto-resumes)";
            string tpText = st.TamperProtected ? "Tamper Protected" : "Tamper Off";
            string catchupText = (st.DisableCatchupQuickScan && st.DisableCatchupFullScan) ? "Off" : "On";
            _defenderStatusLabel.Text = string.Format(
                "Real-Time: {0} ({1})  |  Scan CPU Cap: {2}%  |  Idle-Only: {3}  |  Catch-Up Scans: {4}",
                rtText,
                tpText,
                st.ScanAvgCpuLoadFactor,
                st.ScanOnlyIfIdle ? "Yes" : "No",
                catchupText);
            _defenderStatusLabel.Foreground = st.RealtimeEnabled ? AccentGreen : AccentAmber;
        }

        private void ApplyDefenderScanModeAsync(bool lowImpact)
        {
            SetStatus(lowImpact ? "Applying Low-Impact Defender Scan Mode..." : "Restoring Defender Scan Defaults...", StatusKind.Busy);
            ThreadPool.QueueUserWorkItem(delegate(object state)
            {
                string msg;
                bool ok = SystemToolkit.SetDefenderLowImpactScanMode(lowImpact, out msg);
                DefenderStatusInfo st = SystemToolkit.GetDefenderStatus();
                Dispatcher.BeginInvoke(new Action(delegate
                {
                    UpdateDefenderStatusLabel(st);
                    SetStatus(msg, ok ? StatusKind.Success : StatusKind.Error);
                    RefreshAuditLog();
                }));
            });
        }

        private void RenderDefenderFolders(List<string> folders, HashSet<string> excludedSet)
        {
            if (_defenderListPanel == null)
            {
                return;
            }
            _defenderListPanel.Children.Clear();

            if (folders.Count == 0)
            {
                _defenderListPanel.Children.Add(new TextBlock
                {
                    Text = "No game library folders detected yet. Use 'Browse Folder...' to add a folder.",
                    FontSize = 12,
                    Foreground = TextMuted
                });
                return;
            }

            for (int i = 0; i < folders.Count; i++)
            {
                string folder = folders[i];
                bool isExcluded = excludedSet.Contains(folder);

                Border rowBorder = new Border
                {
                    Background = BgInput,
                    BorderBrush = BorderBrushDark,
                    BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(6),
                    Padding = new Thickness(12, 8, 12, 8),
                    Margin = new Thickness(0, 0, 0, 6)
                };
                Grid rowGrid = new Grid();
                rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

                TextBlock pathTxt = new TextBlock
                {
                    Text = folder,
                    FontSize = 12.5,
                    Foreground = TextPrimary,
                    VerticalAlignment = VerticalAlignment.Center,
                    TextTrimming = TextTrimming.CharacterEllipsis
                };
                Grid.SetColumn(pathTxt, 0);

                Border badge = CreateBadgeBorder(
                    isExcluded ? "EXCLUDED" : "NOT EXCLUDED",
                    isExcluded ? BadgeGreenBg : BadgeNeutralBg,
                    isExcluded ? AccentGreen : TextMuted);
                badge.Margin = new Thickness(10, 0, 10, 0);
                badge.VerticalAlignment = VerticalAlignment.Center;
                Grid.SetColumn(badge, 1);

                Button toggleBtn = CreateStyledButton(
                    isExcluded ? "Remove" : "Add Exclusion",
                    isExcluded ? BgCardHover : AccentBlue,
                    isExcluded ? TextPrimary : Brushes.White,
                    isExcluded ? BorderBrushDark : AccentBlue);
                toggleBtn.Padding = new Thickness(10, 5, 10, 5);
                string capturedFolder = folder;
                bool capturedExcluded = isExcluded;
                toggleBtn.Click += delegate(object s, RoutedEventArgs e)
                {
                    ModifyDefenderExclusionAsync(capturedFolder, !capturedExcluded);
                };
                Grid.SetColumn(toggleBtn, 2);

                rowGrid.Children.Add(pathTxt);
                rowGrid.Children.Add(badge);
                rowGrid.Children.Add(toggleBtn);
                rowBorder.Child = rowGrid;
                _defenderListPanel.Children.Add(rowBorder);
            }
        }

        private void OnBrowseDefenderFolderClick(object sender, RoutedEventArgs e)
        {
            using (System.Windows.Forms.FolderBrowserDialog dlg = new System.Windows.Forms.FolderBrowserDialog())
            {
                dlg.Description = "Select a game folder to exclude from Windows Defender real-time scanning";
                dlg.ShowNewFolderButton = false;
                if (dlg.ShowDialog() == System.Windows.Forms.DialogResult.OK &&
                    !string.IsNullOrWhiteSpace(dlg.SelectedPath))
                {
                    ModifyDefenderExclusionAsync(dlg.SelectedPath, true);
                }
            }
        }

        private void ModifyDefenderExclusionAsync(string folderPath, bool add)
        {
            SetStatus(string.Format("{0} Defender exclusion for {1}...", add ? "Adding" : "Removing", folderPath), StatusKind.Busy);
            ThreadPool.QueueUserWorkItem(delegate(object state)
            {
                string msg;
                bool ok = add
                    ? SystemToolkit.AddDefenderExclusion(folderPath, out msg)
                    : SystemToolkit.RemoveDefenderExclusion(folderPath, out msg);

                if (ok && _config != null && _config.ExcludedGameFolders != null)
                {
                    if (add && !ListContainsIgnoreCase(_config.ExcludedGameFolders, folderPath))
                    {
                        _config.ExcludedGameFolders.Add(folderPath);
                        SystemToolkit.SaveConfig(_config);
                    }
                    else if (!add)
                    {
                        RemoveIgnoreCase(_config.ExcludedGameFolders, folderPath);
                        SystemToolkit.SaveConfig(_config);
                    }
                }

                Dispatcher.BeginInvoke(new Action(delegate
                {
                    SetStatus(msg, ok ? StatusKind.Success : StatusKind.Error);
                    RefreshDefenderFoldersAsync();
                    RefreshAuditLog();
                }));
            });
        }

        private void ScanBloatAppsAsync()
        {
            SetStatus("Scanning installed AppX packages...", StatusKind.Busy);
            ThreadPool.QueueUserWorkItem(delegate(object state)
            {
                List<BloatAppInfo> apps = SystemToolkit.GetInstalledBloatApps();
                Dispatcher.BeginInvoke(new Action(delegate
                {
                    RenderBloatList(apps);
                    SetStatus(string.Format("Found {0} removable non-protected AppX package(s).", apps.Count), StatusKind.Success);
                }));
            });
        }

        private void RenderBloatList(List<BloatAppInfo> apps)
        {
            _bloatRows.Clear();
            _bloatListPanel.Children.Clear();

            if (apps == null || apps.Count == 0)
            {
                _bloatCountLabel.Text = "No removable bloat AppX packages detected.";
                return;
            }

            int recCount = 0;
            for (int i = 0; i < apps.Count; i++)
            {
                BloatAppInfo info = apps[i];
                if (info.RecommendedRemove) recCount++;

                Grid row = new Grid { Margin = new Thickness(0, 3, 0, 3) };
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

                CheckBox chk = CreateDarkCheckBox(info.Name);
                chk.IsChecked = info.RecommendedRemove;
                chk.Margin = new Thickness(0);
                Grid.SetColumn(chk, 0);

                Border catBadge = CreateBadgeBorder(
                    info.RecommendedRemove ? "RECOMMENDED BLOAT" : "OPTIONAL STORE APP",
                    info.RecommendedRemove ? BadgeAmberBg : BadgeNeutralBg,
                    info.RecommendedRemove ? AccentAmber : TextMuted);
                catBadge.VerticalAlignment = VerticalAlignment.Center;
                Grid.SetColumn(catBadge, 1);

                row.Children.Add(chk);
                row.Children.Add(catBadge);
                _bloatListPanel.Children.Add(row);

                _bloatRows.Add(new BloatRowItem { Info = info, CheckBox = chk });
            }

            _bloatCountLabel.Text = string.Format(
                "Detected {0} removable package(s) ({1} pre-checked as recommended bloat). Protected apps are excluded.",
                apps.Count, recCount);
        }

        private void UninstallSelectedBloatAsync()
        {
            List<string> selected = new List<string>();
            for (int i = 0; i < _bloatRows.Count; i++)
            {
                if (_bloatRows[i].CheckBox.IsChecked == true)
                {
                    selected.Add(_bloatRows[i].Info.Name);
                }
            }

            if (selected.Count == 0)
            {
                SetStatus("No AppX packages selected for removal.", StatusKind.Warning);
                return;
            }

            MessageBoxResult confirm = MessageBox.Show(
                string.Format("Uninstall {0} selected AppX package(s)?", selected.Count),
                "Confirm AppX Removal",
                MessageBoxButton.YesNo,
                MessageBoxImage.Question);
            if (confirm != MessageBoxResult.Yes)
            {
                return;
            }

            BeginBatchTask(string.Format("Removing {0} AppX package(s)...", selected.Count));
            ThreadPool.QueueUserWorkItem(delegate(object state)
            {
                int removed = 0;
                int failed = 0;
                try
                {
                    for (int i = 0; i < selected.Count; i++)
                    {
                        string pkg = selected[i];
                        Dispatcher.BeginInvoke(new Action(delegate
                        {
                            SetStatus(string.Format("Removing ({0}/{1}): {2}", i + 1, selected.Count, pkg), StatusKind.Busy);
                        }));

                        string msg;
                        if (SystemToolkit.RemoveBloatApp(pkg, out msg))
                        {
                            removed++;
                        }
                        else
                        {
                            failed++;
                        }
                    }

                    List<BloatAppInfo> refreshed = SystemToolkit.GetInstalledBloatApps();
                    Dispatcher.BeginInvoke(new Action(delegate
                    {
                        RenderBloatList(refreshed);
                        RefreshAuditLog();
                        SetStatus(string.Format("AppX debloat finished: {0} removed, {1} failed.", removed, failed),
                            failed == 0 ? StatusKind.Success : StatusKind.Warning);
                    }));
                }
                finally
                {
                    EndBatchTask();
                }
            });
        }

        private void UninstallOneDriveAsync()
        {
            MessageBoxResult confirm = MessageBox.Show(
                "Stop and uninstall Microsoft OneDrive (and clean its startup Run entry)?\n\nYour local files remain untouched.",
                "Confirm OneDrive Uninstall",
                MessageBoxButton.YesNo,
                MessageBoxImage.Warning);
            if (confirm != MessageBoxResult.Yes)
            {
                return;
            }

            BeginBatchTask("Uninstalling Microsoft OneDrive...");
            ThreadPool.QueueUserWorkItem(delegate(object state)
            {
                try
                {
                    string msg;
                    bool ok = SystemToolkit.RemoveOneDrive(out msg);
                    Dispatcher.BeginInvoke(new Action(delegate
                    {
                        RefreshAuditLog();
                        SetStatus(msg, ok ? StatusKind.Success : StatusKind.Warning);
                    }));
                }
                finally
                {
                    EndBatchTask();
                }
            });
        }

        private void SaveGameModeSettings()
        {
            if (_config == null)
            {
                _config = SystemToolkit.LoadConfig();
            }

            _config.AutoGameModeEnabled = (_chkAutoGameMode.IsChecked == true);
            _config.AutoStandbyTrimEnabled = (_chkAutoStandby.IsChecked == true);
            _config.AutoPauseSysMain = (_chkAutoSysMain.IsChecked == true);
            _config.AutoDefenderGameModeEnabled = (_chkAutoDefenderGameMode.IsChecked == true);
            _config.ThermalSafeBoostLimit = (_chkThermalSafe.IsChecked == true);
            SystemToolkit.SaveConfig(_config);
            bool thermalSafe = _config.ThermalSafeBoostLimit;
            ThreadPool.QueueUserWorkItem(delegate(object state)
            {
                string g;
                string b;
                SystemToolkit.EnsureWinTunePowerPlans(thermalSafe, true, out g, out b);
            });
            AuditLogger.Log("SaveGameModeConfig", "config.json", "Success", "Updated Auto Game Mode preferences.");
            SetStatus("Saved Auto Game Mode settings to config.json (tray watcher picks up changes automatically).", StatusKind.Success);
            RefreshAuditLog();
        }

        private void UpdateTrayWatcherStatus()
        {
            bool running = IsTrayWatcherRunning();
            string text = running ? "Tray Watcher: Running" : "Tray Watcher: Not Running";
            Brush color = running ? AccentGreen : TextMuted;

            if (_trayStatusLabel != null)
            {
                _trayStatusLabel.Text = text;
                _trayStatusLabel.Foreground = color;
            }
            if (_sidebarTrayBadge != null)
            {
                _sidebarTrayBadge.Text = running ? "Tray: Running" : "Tray: Stopped";
                _sidebarTrayBadge.Foreground = color;
            }
        }

        private static bool IsTrayWatcherRunning()
        {
            string[] names = new string[] { @"Global\WinTune.Tray.v1", @"Local\WinTune.Tray.v1" };
            for (int i = 0; i < names.Length; i++)
            {
                try
                {
                    using (Mutex existing = Mutex.OpenExisting(names[i]))
                    {
                        return true;
                    }
                }
                catch
                {
                }
            }
            return false;
        }

        private void LaunchOrRestartTrayWatcherAsync()
        {
            SaveGameModeSettings();
            SetStatus("Launching / restarting WinTune Tray Watcher...", StatusKind.Busy);

            ThreadPool.QueueUserWorkItem(delegate(object state)
            {
                try
                {
                    KillExistingTrayProcesses();
                    Thread.Sleep(400);

                    string exePath = Process.GetCurrentProcess().MainModule.FileName;
                    ProcessStartInfo psi = new ProcessStartInfo();
                    psi.FileName = exePath;
                    psi.Arguments = "--tray";
                    psi.UseShellExecute = true;
                    Process.Start(psi);

                    Thread.Sleep(500);
                    Dispatcher.BeginInvoke(new Action(delegate
                    {
                        UpdateTrayWatcherStatus();
                        SetStatus("Tray GameModeWatcher launched.", StatusKind.Success);
                    }));
                }
                catch (Exception ex)
                {
                    Dispatcher.BeginInvoke(new Action(delegate
                    {
                        UpdateTrayWatcherStatus();
                        SetStatus("Failed to launch tray watcher: " + ex.Message, StatusKind.Error);
                    }));
                }
            });
        }

        private static void KillExistingTrayProcesses()
        {
            try
            {
                int currentPid = Process.GetCurrentProcess().Id;
                using (ManagementObjectSearcher searcher = new ManagementObjectSearcher(
                    "SELECT ProcessId, CommandLine FROM Win32_Process WHERE Name = 'WinTune.exe'"))
                using (ManagementObjectCollection results = searcher.Get())
                {
                    foreach (ManagementObject obj in results)
                    {
                        using (obj)
                        {
                            object pidObj = obj["ProcessId"];
                            object cmdObj = obj["CommandLine"];
                            int pid = pidObj != null ? Convert.ToInt32(pidObj, CultureInfo.InvariantCulture) : -1;
                            string cmd = cmdObj != null ? cmdObj.ToString() : string.Empty;

                            if (pid > 0 && pid != currentPid &&
                                cmd.IndexOf("--tray", StringComparison.OrdinalIgnoreCase) >= 0)
                            {
                                try
                                {
                                    using (Process p = Process.GetProcessById(pid))
                                    {
                                        p.Kill();
                                        p.WaitForExit(3000);
                                    }
                                }
                                catch
                                {
                                }
                            }
                        }
                    }
                }
            }
            catch
            {
            }
        }

        private void ScanInstalledGamesAsync()
        {
            SetStatus("Scanning installed game executables and Optimus GPU preferences...", StatusKind.Busy);
            ThreadPool.QueueUserWorkItem(delegate(object state)
            {
                List<GameExeEntry> games = SystemToolkit.ScanInstalledGames();
                Dispatcher.BeginInvoke(new Action(delegate
                {
                    RenderGamesList(games);
                    SetStatus(string.Format("Found {0} game executable(s).", games.Count), StatusKind.Success);
                }));
            });
        }

        private void OnAddGameExeClick(object sender, RoutedEventArgs e)
        {
            OpenFileDialog dlg = new OpenFileDialog();
            dlg.Title = "Select Game Executable";
            dlg.Filter = "Executable Files (*.exe)|*.exe";
            if (dlg.ShowDialog() == true && !string.IsNullOrWhiteSpace(dlg.FileName))
            {
                if (_config == null) _config = SystemToolkit.LoadConfig();
                if (!ListContainsIgnoreCase(_config.MonitoredGames, dlg.FileName))
                {
                    _config.MonitoredGames.Add(dlg.FileName);
                    SystemToolkit.SaveConfig(_config);
                }
                SetStatus("Added game executable: " + dlg.FileName, StatusKind.Success);
                ScanInstalledGamesAsync();
            }
        }

        private void RenderGamesList(List<GameExeEntry> games)
        {
            if (_gamesListPanel == null)
            {
                return;
            }
            _gamesListPanel.Children.Clear();

            if (games == null || games.Count == 0)
            {
                _gamesCountLabel.Text = "No games detected in default roots. Use 'Add Game .exe...' to add any game manually.";
                return;
            }

            _gamesCountLabel.Text = string.Format("Found {0} game executable(s):", games.Count);
            for (int i = 0; i < games.Count; i++)
            {
                GameExeEntry entry = games[i];
                Border rowBorder = new Border
                {
                    Background = BgInput,
                    BorderBrush = BorderBrushDark,
                    BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(6),
                    Padding = new Thickness(12, 8, 12, 8),
                    Margin = new Thickness(0, 0, 0, 6)
                };

                Grid g = new Grid();
                g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

                StackPanel info = new StackPanel { Margin = new Thickness(0, 0, 12, 0), VerticalAlignment = VerticalAlignment.Center };
                info.Children.Add(new TextBlock
                {
                    Text = entry.Name,
                    FontSize = 13,
                    FontWeight = FontWeights.SemiBold,
                    Foreground = TextPrimary
                });
                info.Children.Add(new TextBlock
                {
                    Text = entry.ExePath,
                    FontSize = 11,
                    Foreground = TextSubtle,
                    TextTrimming = TextTrimming.CharacterEllipsis
                });
                Grid.SetColumn(info, 0);

                Button monBtn = CreateStyledButton(
                    entry.IsMonitored ? "Monitored (Auto Mode)" : "Monitor Auto Game Mode",
                    entry.IsMonitored ? BadgeGreenBg : BgCardHover,
                    entry.IsMonitored ? AccentGreen : TextPrimary,
                    entry.IsMonitored ? AccentGreen : BorderBrushDark);
                monBtn.Margin = new Thickness(0, 0, 8, 0);
                monBtn.Padding = new Thickness(10, 5, 10, 5);

                Button gpuBtn = CreateStyledButton(
                    entry.GpuPreferenceHighPerf ? "GTX 1050 Ti Forced" : "Force GTX 1050 Ti (Optimus High Perf)",
                    entry.GpuPreferenceHighPerf ? BadgeBlueBg : BgCardHover,
                    entry.GpuPreferenceHighPerf ? AccentBlue : TextPrimary,
                    entry.GpuPreferenceHighPerf ? AccentBlue : BorderBrushDark);
                gpuBtn.Padding = new Thickness(10, 5, 10, 5);

                GameExeEntry captured = entry;
                monBtn.Click += delegate(object s, RoutedEventArgs e)
                {
                    ToggleGameMonitored(captured);
                };
                gpuBtn.Click += delegate(object s, RoutedEventArgs e)
                {
                    ToggleGameGpuPreference(captured);
                };

                Grid.SetColumn(monBtn, 1);
                Grid.SetColumn(gpuBtn, 2);

                g.Children.Add(info);
                g.Children.Add(monBtn);
                g.Children.Add(gpuBtn);
                rowBorder.Child = g;
                _gamesListPanel.Children.Add(rowBorder);
            }
        }

        private void ToggleGameMonitored(GameExeEntry entry)
        {
            if (_config == null) _config = SystemToolkit.LoadConfig();
            if (entry.IsMonitored)
            {
                RemoveIgnoreCase(_config.MonitoredGames, entry.ExePath);
                RemoveIgnoreCase(_config.MonitoredGames, Path.GetFileName(entry.ExePath));
                RemoveIgnoreCase(_config.MonitoredGames, entry.Name);
                SetStatus("Removed '" + entry.Name + "' from Auto Game Mode watchlist.", StatusKind.Success);
            }
            else
            {
                if (!ListContainsIgnoreCase(_config.MonitoredGames, entry.ExePath))
                {
                    _config.MonitoredGames.Add(entry.ExePath);
                }
                SetStatus("Added '" + entry.Name + "' to Auto Game Mode watchlist.", StatusKind.Success);
            }

            SystemToolkit.SaveConfig(_config);
            ScanInstalledGamesAsync();
        }

        private void ToggleGameGpuPreference(GameExeEntry entry)
        {
            bool enable = !entry.GpuPreferenceHighPerf;
            string msg;
            bool ok = SystemToolkit.SetOptimusHighPerformance(entry.ExePath, enable, out msg);
            if (ok && _config != null && _config.GpuPreferenceGames != null)
            {
                if (enable && !ListContainsIgnoreCase(_config.GpuPreferenceGames, entry.ExePath))
                {
                    _config.GpuPreferenceGames.Add(entry.ExePath);
                }
                else if (!enable)
                {
                    RemoveIgnoreCase(_config.GpuPreferenceGames, entry.ExePath);
                }
                SystemToolkit.SaveConfig(_config);
            }
            SetStatus(msg, ok ? StatusKind.Success : StatusKind.Error);
            ScanInstalledGamesAsync();
            RefreshAuditLog();
        }

        private void RefreshSafetyOverview()
        {
            bool hasBaseline = _baseline.HasBaseline();
            BaselineSnapshot snap = hasBaseline ? _baseline.LoadBaseline() : null;

            if (_sidebarBaselineBadge != null)
            {
                _sidebarBaselineBadge.Text = snap != null
                    ? string.Format("Baseline: Ready ({0})", snap.Entries != null ? snap.Entries.Count : 0)
                    : "Baseline: Not Captured";
                _sidebarBaselineBadge.Foreground = snap != null ? AccentGreen : AccentAmber;
            }

            if (_recBaselineInfoVal != null)
            {
                if (snap != null)
                {
                    int entryCount = snap.Entries != null ? snap.Entries.Count : 0;
                    _recBaselineInfoVal.Text = string.Format("{0} ({1} entries)", snap.CreatedAtUtc ?? "--", entryCount);
                    _recBaselineInfoVal.Foreground = AccentGreen;
                }
                else
                {
                    _recBaselineInfoVal.Text = "Not captured yet";
                    _recBaselineInfoVal.Foreground = AccentAmber;
                }
            }

            if (_recSysRestoreVal != null)
            {
                if (snap != null)
                {
                    _recSysRestoreVal.Text = snap.RestorePointCreated
                        ? "Created (" + (snap.RestorePointNote ?? "OK") + ")"
                        : (snap.RestorePointNote ?? "Skipped/Disabled");
                    _recSysRestoreVal.Foreground = snap.RestorePointCreated ? AccentGreen : AccentAmber;
                }
                else
                {
                    _recSysRestoreVal.Text = IsSystemRestoreEnabledInRegistry() ? "Enabled on C: (Pending Baseline)" : "Pending / Check Windows Protection";
                    _recSysRestoreVal.Foreground = TextPrimary;
                }
            }

            if (_recRegExportPathVal != null)
            {
                _recRegExportPathVal.Text = File.Exists(_baseline.BaselineRegPath)
                    ? _baseline.BaselineRegPath
                    : "(Pending) " + _baseline.BaselineRegPath;
            }

            if (_recScriptPathVal != null)
            {
                _recScriptPathVal.Text = File.Exists(_baseline.RestoreScriptPath)
                    ? _baseline.RestoreScriptPath
                    : "(Pending) " + _baseline.RestoreScriptPath;
            }
        }

        private static bool IsSystemRestoreEnabledInRegistry()
        {
            try
            {
                using (RegistryKey hklm = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64))
                using (RegistryKey sr = hklm.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion\SystemRestore", false))
                {
                    if (sr != null)
                    {
                        object dis = sr.GetValue("DisableSR");
                        if (dis != null && Convert.ToInt32(dis, CultureInfo.InvariantCulture) == 1)
                        {
                            return false;
                        }
                        return true;
                    }
                }
            }
            catch
            {
            }
            return false;
        }

        private void CreateBaselineSnapshotAsync()
        {
            BeginBatchTask("Creating baseline snapshot & System Restore Point...");
            ThreadPool.QueueUserWorkItem(delegate(object state)
            {
                try
                {
                    if (_catalog == null || _catalog.Tweaks == null || _catalog.Tweaks.Count == 0)
                    {
                        string path = Program.ResolveCatalogPath();
                        if (!string.IsNullOrEmpty(path))
                        {
                            _catalog = _engine.LoadCatalog(path);
                        }
                    }

                    bool existedBefore = _baseline.HasBaseline();
                    BaselineSnapshot snap = _baseline.EnsureBaselineAndRestorePoint(_catalog, delegate(string msg)
                    {
                        Dispatcher.BeginInvoke(new Action(delegate
                        {
                            SetStatus(msg, StatusKind.Busy);
                        }));
                    });

                    string statusMsg;
                    if (existedBefore)
                    {
                        string rpMsg;
                        bool rpOk = _baseline.CreateRestorePoint("WinTune Manual Restore Point", out rpMsg);
                        statusMsg = string.Format("Original baseline preserved ({0} entries). Fresh restore point: {1}",
                            snap != null && snap.Entries != null ? snap.Entries.Count : 0,
                            rpOk ? "Created" : rpMsg);
                    }
                    else
                    {
                        statusMsg = string.Format("Baseline snapshot captured ({0} entries).",
                            snap != null && snap.Entries != null ? snap.Entries.Count : 0);
                    }

                    Dispatcher.BeginInvoke(new Action(delegate
                    {
                        RefreshSafetyOverview();
                        RefreshAuditLog();
                        SetStatus(statusMsg, StatusKind.Success);
                    }));
                }
                catch (Exception ex)
                {
                    Dispatcher.BeginInvoke(new Action(delegate
                    {
                        SetStatus("Baseline snapshot failed: " + ex.Message, StatusKind.Error);
                    }));
                }
                finally
                {
                    EndBatchTask();
                }
            });
        }

        private void RestoreAllStockWithConfirm()
        {
            MessageBoxResult res = MessageBox.Show(
                "This will revert ALL applied WinTune tweaks back to their captured stock baseline values and restore your original power plan.\n\n" +
                "Continue with 1-Click Restore Stock Windows?",
                "Confirm 1-Click Restore Stock Windows",
                MessageBoxButton.YesNo,
                MessageBoxImage.Warning);

            if (res != MessageBoxResult.Yes)
            {
                return;
            }

            BeginBatchTask("Restoring all WinTune tweaks to stock baseline...");
            ThreadPool.QueueUserWorkItem(delegate(object state)
            {
                try
                {
                    int reverted = _engine.RestoreAllToBaseline(_catalog, _baseline, delegate(string msg)
                    {
                        Dispatcher.BeginInvoke(new Action(delegate
                        {
                            SetStatus(msg, StatusKind.Busy);
                        }));
                    });

                    List<TweakStatusResult> list = _engine.CheckAll(_catalog);
                    Dictionary<string, TweakStatusResult> map = ToStatusMap(list);

                    Dispatcher.BeginInvoke(new Action(delegate
                    {
                        _statuses = map;
                        RenderCatalogList();
                        UpdateDashboardCatalogSummary();
                        RefreshSafetyOverview();
                        RefreshAuditLog();
                        SetStatus(string.Format("Restore complete: {0} tweak(s) reverted to baseline. Reboot recommended.", reverted), StatusKind.Success);
                    }));
                }
                catch (Exception ex)
                {
                    Dispatcher.BeginInvoke(new Action(delegate
                    {
                        SetStatus("Restore failed: " + ex.Message, StatusKind.Error);
                    }));
                }
                finally
                {
                    EndBatchTask();
                }
            });
        }

        private void ExportDiagnosticsAsync()
        {
            BeginBatchTask("Exporting WinTune diagnostics ZIP...");
            ThreadPool.QueueUserWorkItem(delegate(object state)
            {
                try
                {
                    string zipPath = _engine.ExportDiagnosticsZip(_catalog);
                    Dispatcher.BeginInvoke(new Action(delegate
                    {
                        RefreshAuditLog();
                        SetStatus("Exported diagnostics ZIP: " + zipPath, StatusKind.Success);
                    }));
                }
                catch (Exception ex)
                {
                    Dispatcher.BeginInvoke(new Action(delegate
                    {
                        SetStatus("Diagnostics export failed: " + ex.Message, StatusKind.Error);
                    }));
                }
                finally
                {
                    EndBatchTask();
                }
            });
        }

        private void RefreshAuditLog()
        {
            if (_auditLogBox == null)
            {
                return;
            }

            List<string> lines = AuditLogger.ReadRecentLines(200);
            if (lines.Count == 0)
            {
                _auditLogBox.Text = "(No audit entries recorded yet.)";
                return;
            }

            StringBuilder sb = new StringBuilder();
            for (int i = lines.Count - 1; i >= 0; i--)
            {
                sb.AppendLine(lines[i]);
            }
            _auditLogBox.Text = sb.ToString();
        }

        #endregion

        #region Helpers & Custom Fluent Dark Controls

        private enum StatusKind
        {
            Success,
            Busy,
            Warning,
            Error
        }

        private void BeginBatchTask(string message)
        {
            Interlocked.Increment(ref _activeBatchTasks);
            SetStatus(message, StatusKind.Busy);
            UpdateTaskStateLabel();
        }

        private void EndBatchTask()
        {
            int remaining = Interlocked.Decrement(ref _activeBatchTasks);
            if (remaining < 0)
            {
                Interlocked.Exchange(ref _activeBatchTasks, 0);
            }
            Dispatcher.BeginInvoke(new Action(delegate
            {
                UpdateTaskStateLabel();
            }));
        }

        private void UpdateTaskStateLabel()
        {
            if (_sidebarTaskStateText == null) return;
            int active = Thread.VolatileRead(ref _activeBatchTasks);
            _sidebarTaskStateText.Text = active > 0
                ? string.Format("State: Running ({0} task)", active)
                : "State: Idle";
            _sidebarTaskStateText.Foreground = active > 0 ? AccentAmber : TextSubtle;
        }

        private void SetStatus(string text, StatusKind kind)
        {
            if (_footerStatusText == null || _footerStatusDot == null)
            {
                return;
            }

            _footerStatusText.Text = text ?? string.Empty;
            if (kind == StatusKind.Success)
            {
                _footerStatusDot.Fill = AccentGreen;
                _footerStatusText.Foreground = TextPrimary;
            }
            else if (kind == StatusKind.Busy)
            {
                _footerStatusDot.Fill = AccentBlue;
                _footerStatusText.Foreground = TextPrimary;
            }
            else if (kind == StatusKind.Warning)
            {
                _footerStatusDot.Fill = AccentAmber;
                _footerStatusText.Foreground = AccentAmber;
            }
            else
            {
                _footerStatusDot.Fill = AccentRed;
                _footerStatusText.Foreground = AccentRed;
            }
        }

        private static Dictionary<string, TweakStatusResult> ToStatusMap(List<TweakStatusResult> list)
        {
            Dictionary<string, TweakStatusResult> map = new Dictionary<string, TweakStatusResult>(StringComparer.OrdinalIgnoreCase);
            if (list != null)
            {
                for (int i = 0; i < list.Count; i++)
                {
                    if (list[i] != null && !string.IsNullOrEmpty(list[i].TweakId))
                    {
                        map[list[i].TweakId] = list[i];
                    }
                }
            }
            return map;
        }

        private static double ClampPercent(double value)
        {
            if (value < 0.0) return 0.0;
            if (value > 100.0) return 100.0;
            return value;
        }

        private static bool ContainsIgnoreCase(string source, string term)
        {
            if (string.IsNullOrEmpty(source) || string.IsNullOrEmpty(term))
            {
                return false;
            }
            return source.IndexOf(term, StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private static bool ListContainsIgnoreCase(List<string> list, string item)
        {
            if (list == null || string.IsNullOrEmpty(item)) return false;
            for (int i = 0; i < list.Count; i++)
            {
                if (string.Equals(list[i], item, StringComparison.OrdinalIgnoreCase)) return true;
            }
            return false;
        }

        private static void RemoveIgnoreCase(List<string> list, string item)
        {
            if (list == null || string.IsNullOrEmpty(item)) return;
            for (int i = list.Count - 1; i >= 0; i--)
            {
                if (string.Equals(list[i], item, StringComparison.OrdinalIgnoreCase))
                {
                    list.RemoveAt(i);
                }
            }
        }

        private static Brush FreezeBrush(string hex)
        {
            Color color = (Color)ColorConverter.ConvertFromString(hex);
            SolidColorBrush brush = new SolidColorBrush(color);
            brush.Freeze();
            return brush;
        }

        private static TextBlock CreateSectionTitle(string text)
        {
            return new TextBlock
            {
                Text = text,
                FontSize = 14,
                FontWeight = FontWeights.SemiBold,
                Foreground = TextPrimary
            };
        }

        private static Border CreateCardBorder(Thickness padding)
        {
            return new Border
            {
                Background = BgCard,
                BorderBrush = BorderBrushDark,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(8),
                Padding = padding
            };
        }

        private static Border CreateBadgeBorder(string text, Brush bg, Brush fg)
        {
            return new Border
            {
                Background = bg,
                BorderBrush = fg,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(4),
                Padding = new Thickness(7, 2, 7, 2),
                Child = new TextBlock
                {
                    Text = text,
                    FontSize = 10,
                    FontWeight = FontWeights.Bold,
                    Foreground = fg
                }
            };
        }

        private static ScrollViewer CreateDarkScrollViewer()
        {
            return new ScrollViewer
            {
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled
            };
        }

        private static Button CreateStyledButton(string text, Brush bg, Brush fg, Brush borderBrush)
        {
            Button btn = new Button
            {
                Content = text,
                Background = bg,
                Foreground = fg,
                BorderBrush = borderBrush,
                BorderThickness = new Thickness(1),
                Padding = new Thickness(12, 7, 12, 7),
                FontSize = 12,
                FontWeight = FontWeights.Medium,
                Cursor = Cursors.Hand
            };

            ControlTemplate tpl = new ControlTemplate(typeof(Button));
            FrameworkElementFactory border = new FrameworkElementFactory(typeof(Border));
            border.Name = "BtnBorder";
            border.SetValue(Border.BackgroundProperty, new TemplateBindingExtension(Control.BackgroundProperty));
            border.SetValue(Border.BorderBrushProperty, new TemplateBindingExtension(Control.BorderBrushProperty));
            border.SetValue(Border.BorderThicknessProperty, new TemplateBindingExtension(Control.BorderThicknessProperty));
            border.SetValue(Border.PaddingProperty, new TemplateBindingExtension(Control.PaddingProperty));
            border.SetValue(Border.CornerRadiusProperty, new CornerRadius(6));

            FrameworkElementFactory cp = new FrameworkElementFactory(typeof(ContentPresenter));
            cp.SetValue(ContentPresenter.HorizontalAlignmentProperty, HorizontalAlignment.Center);
            cp.SetValue(ContentPresenter.VerticalAlignmentProperty, VerticalAlignment.Center);
            border.AppendChild(cp);
            tpl.VisualTree = border;

            Trigger hover = new Trigger { Property = UIElement.IsMouseOverProperty, Value = true };
            hover.Setters.Add(new Setter(UIElement.OpacityProperty, 0.9));
            tpl.Triggers.Add(hover);

            Trigger pressed = new Trigger { Property = ButtonBase.IsPressedProperty, Value = true };
            pressed.Setters.Add(new Setter(UIElement.OpacityProperty, 0.78));
            tpl.Triggers.Add(pressed);

            Trigger disabled = new Trigger { Property = UIElement.IsEnabledProperty, Value = false };
            disabled.Setters.Add(new Setter(UIElement.OpacityProperty, 0.42));
            tpl.Triggers.Add(disabled);

            btn.Template = tpl;
            return btn;
        }

        private static TextBox CreateDarkTextBox(string placeholder)
        {
            TextBox tb = new TextBox
            {
                Background = BgInput,
                Foreground = TextPrimary,
                CaretBrush = AccentBlue,
                BorderBrush = BorderBrushDark,
                BorderThickness = new Thickness(1),
                Padding = new Thickness(9, 6, 9, 6),
                FontSize = 12,
                Tag = placeholder
            };
            return tb;
        }

        private static CheckBox CreateDarkCheckBox(string label)
        {
            return new CheckBox
            {
                Content = new TextBlock
                {
                    Text = label,
                    Foreground = TextPrimary,
                    FontSize = 12.5,
                    TextWrapping = TextWrapping.Wrap
                },
                Margin = new Thickness(0, 5, 0, 5),
                VerticalContentAlignment = VerticalAlignment.Center
            };
        }

        #endregion
    }
}
