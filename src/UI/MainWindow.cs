using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Drawing;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using SystemReduct.Native;
using SystemReduct.Services;
using Forms = System.Windows.Forms;

namespace SystemReduct.UI
{
    public class MainWindow : Window
    {
        private readonly SystemMonitor _monitor = new SystemMonitor();
        private readonly MemoryReducer _memoryReducer = new MemoryReducer();
        private readonly CpuReducer _cpuReducer = new CpuReducer();
        private readonly DiskNetworkReducer _diskNetReducer = new DiskNetworkReducer();
        private readonly ProcessCatalog _processCatalog = new ProcessCatalog();
        private readonly ConfigService _configService = new ConfigService();
        private readonly RuleEngine _ruleEngine = new RuleEngine();
        private readonly ProfileManager _profileManager = new ProfileManager();
        private AppConfig _config;
        private bool _isLoadingConfig;

        // Global Hotkeys (Win32 HWND)
        private IntPtr _hwnd = IntPtr.Zero;
        private HwndSource _hwndSource;
        private bool _hotkeysRegistered;

        // Profile bar widgets
        private Button _btnProfileNormal;
        private Button _btnProfileGame;
        private Button _btnProfileEco;
        private CheckBox _cbGlobalHotkeys;
        private TextBlock _txtProfileDesc;

        private readonly DispatcherTimer _uiTimer = new DispatcherTimer();
        private readonly Dictionary<string, UIElement> _views = new Dictionary<string, UIElement>();
        private readonly Dictionary<string, Button> _navButtons = new Dictionary<string, Button>();

        private Grid _contentHost;
        private TextBlock _statusBanner;

        // Overview widgets
        private GaugeControl _cpuGauge;
        private GaugeControl _ramGauge;
        private GaugeControl _diskGauge;
        private GaugeControl _gpuGauge;
        private GaugeControl _netGauge;

        private SparklineCanvas _cpuSpark;
        private SparklineCanvas _ramSpark;
        private SparklineCanvas _diskSpark;
        private SparklineCanvas _gpuSpark;
        private SparklineCanvas _netSpark;

        private TextBlock _cpuCardSub;
        private TextBlock _ramCardSub;
        private TextBlock _diskCardSub;
        private TextBlock _gpuCardSub;
        private TextBlock _netCardSub;

        // RAM tab widgets
        private CheckBox _cbWorkingSets;
        private CheckBox _cbFileCache;
        private CheckBox _cbStandby;
        private CheckBox _cbLowStandby;
        private CheckBox _cbModified;
        private CheckBox _cbCombine;
        private CheckBox _cbRegistry;
        private CheckBox _cbAutoCleanRam;
        private Slider _sliderAutoRam;
        private TextBlock _txtAutoRamLabel;
        private TextBlock _txtRamSessionFreed;
        private TextBlock _txtRamLiveDetail;
        private ColumnDefinition _colRamActive;
        private ColumnDefinition _colRamModified;
        private ColumnDefinition _colRamStandby;
        private ColumnDefinition _colRamFree;
        private TextBlock _txtRamBreakdown;
        private TextBlock _txtRamKernelStats;
        private double _sessionFreedMb;
        private DateTime _lastAutoRamClean = DateTime.MinValue;

        // CPU tab widgets
        private TextBlock _txtCpuFreqStats;
        private WrapPanel _coreBarsPanel;
        private readonly List<ProgressBar> _coreBars = new List<ProgressBar>();
        private readonly List<TextBlock> _coreLabels = new List<TextBlock>();
        private CheckBox _cbProBalance;
        private Slider _sliderProBalance;
        private TextBlock _txtProBalanceLabel;
        private TextBlock _txtProBalanceStatus;
        private TextBlock _txtCpuPowerActive;
        private Button _btnPowerSaver;
        private Button _btnPowerBalanced;
        private Button _btnPowerHigh;

        // Processes tab widgets
        private DataGrid _procGrid;
        private TextBox _txtProcFilter;
        private ComboBox _cmbProcSort;
        private CheckBox _cbHideSystem;
        private TextBlock _txtProcCount;
        private List<ProcessItem> _latestProcesses = new List<ProcessItem>();

        // Saved Rules tab widgets
        private CheckBox _cbAutoApplyRules;
        private TextBlock _txtRulesStatus;
        private TextBox _txtRuleProcessName;
        private ComboBox _cmbRuleCpuCap;
        private CheckBox _cbRuleEco;
        private CheckBox _cbRuleLowIo;
        private CheckBox _cbRuleHalfCores;
        private CheckBox _cbRuleTrimRam;
        private DataGrid _rulesGrid;

        // Disk/GPU/Net tab widgets
        private TextBlock _txtDiskDetail;
        private ProgressBar _pbDriveC;
        private TextBlock _txtGpuDetail;
        private TextBlock _txtNetDetail;

        // API Log tab widgets
        private DataGrid _logGrid;
        private readonly ObservableCollection<ApiLogEntry> _logItems = new ObservableCollection<ApiLogEntry>();

        // System Tray
        private Forms.NotifyIcon _trayIcon;
        private Icon _currentTrayIconHandle;
        private CheckBox _cbStartWithWindows;
        private bool _updatingStartupCheckbox;
        private int _tickCounter;
        private bool _isCapturing;

        public MainWindow() : this(false)
        {
        }

        public MainWindow(bool startMinimized)
        {
            Title = "SystemReduct v1.0 — Otimizador & Estudo de Recursos do Windows";
            Width = 1140;
            Height = 720;
            MinWidth = 960;
            MinHeight = 620;
            WindowStartupLocation = WindowStartupLocation.CenterScreen;
            Background = Theme.BgWindow;
            Foreground = Theme.TextPrimary;
            FontFamily = Theme.FontUi;

            LoadEmbeddedWindowIcon();

            ApiLogger.OnEntryAdded += HandleApiLogAdded;

            _config = _configService.Load();
            _ruleEngine.Enabled = _config.AutoApplyRulesEnabled;
            _ruleEngine.LoadRules(_config.ProcessRules);

            BuildLayout();
            ApplyConfigToUi();
            InitTrayIcon();
            RefreshStartupStatusAsync();

            _memoryReducer.EnsurePrivileges();

            _uiTimer.Interval = TimeSpan.FromMilliseconds(1000);
            _uiTimer.Tick += OnMonitorTick;
            _uiTimer.Start();

            // Primeira coleta imediata
            TriggerCaptureAsync();

            SourceInitialized += OnWindowSourceInitialized;
            Closing += OnWindowClosing;

            if (startMinimized)
            {
                ShowTrayBalloon("SystemReduct", "Iniciado minimizado na bandeja. Atalhos globais e regras ativos.");
            }
        }

        public void EnsureHiddenHandleForTray()
        {
            if (_hwnd != IntPtr.Zero) return;
            WindowInteropHelper helper = new WindowInteropHelper(this);
            _hwnd = helper.EnsureHandle();
            AttachHotkeyHook();
        }

        private void LoadEmbeddedWindowIcon()
        {
            try
            {
                string exePath = Process.GetCurrentProcess().MainModule.FileName;
                using (Icon appIcon = System.Drawing.Icon.ExtractAssociatedIcon(exePath))
                {
                    if (appIcon != null)
                    {
                        this.Icon = Imaging.CreateBitmapSourceFromHIcon(
                            appIcon.Handle,
                            Int32Rect.Empty,
                            System.Windows.Media.Imaging.BitmapSizeOptions.FromEmptyOptions());
                    }
                }
            }
            catch
            {
            }
        }

        private void RefreshStartupStatusAsync()
        {
            ThreadPool.QueueUserWorkItem(delegate
            {
                StartupStatus st = StartupService.GetStatus();
                Dispatcher.BeginInvoke(new Action(delegate
                {
                    if (_cbStartWithWindows == null) return;
                    _updatingStartupCheckbox = true;
                    try
                    {
                        _cbStartWithWindows.IsChecked = st.IsEnabled;
                        _cbStartWithWindows.ToolTip = "Status atual: " + st.ModeDescription;
                    }
                    finally
                    {
                        _updatingStartupCheckbox = false;
                    }
                }));
            });
        }

        private void BuildLayout()
        {
            Grid root = new Grid();
            root.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(225) });
            root.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            // --- SIDEBAR ---
            Border sidebar = new Border();
            sidebar.Background = Theme.BgSidebar;
            sidebar.BorderBrush = Theme.BorderSubtle;
            sidebar.BorderThickness = new Thickness(0, 0, 1, 0);
            sidebar.Padding = new Thickness(14, 18, 14, 16);

            DockPanel sideDock = new DockPanel();
            sideDock.LastChildFill = true;

            // Brand header
            StackPanel brand = new StackPanel();
            brand.Margin = new Thickness(6, 0, 6, 18);
            TextBlock appTitle = new TextBlock();
            appTitle.Text = "SystemReduct";
            appTitle.FontSize = 20;
            appTitle.FontWeight = FontWeights.Bold;
            appTitle.Foreground = Theme.TextPrimary;
            brand.Children.Add(appTitle);

            TextBlock appSub = new TextBlock();
            appSub.Text = "CPU • RAM • Disco • GPU • Rede";
            appSub.FontSize = 11;
            appSub.Foreground = Theme.TextSecondary;
            appSub.Margin = new Thickness(0, 3, 0, 0);
            brand.Children.Add(appSub);
            DockPanel.SetDock(brand, Dock.Top);
            sideDock.Children.Add(brand);

            // Bottom admin badge & tray button
            StackPanel bottomBox = new StackPanel();
            bottomBox.Margin = new Thickness(2, 12, 2, 0);

            bool isAdmin = MemoryReducer.IsAdministrator();
            Border adminPill = new Border();
            adminPill.Background = isAdmin ? Theme.BrushFromHex("#123524") : Theme.BrushFromHex("#3B2611");
            adminPill.BorderBrush = isAdmin ? Theme.AccentSuccess : Theme.AccentDisk;
            adminPill.BorderThickness = new Thickness(1);
            adminPill.CornerRadius = new CornerRadius(6);
            adminPill.Padding = new Thickness(10, 7, 10, 7);
            adminPill.Margin = new Thickness(0, 0, 0, 8);

            StackPanel adminStack = new StackPanel();
            TextBlock adminTxt = new TextBlock();
            adminTxt.Text = isAdmin ? "Modo Administrador" : "Modo Usuario";
            adminTxt.FontSize = 12;
            adminTxt.FontWeight = FontWeights.SemiBold;
            adminTxt.Foreground = isAdmin ? Theme.AccentSuccess : Theme.AccentDisk;
            adminStack.Children.Add(adminTxt);

            TextBlock adminHint = new TextBlock();
            adminHint.Text = isAdmin
                ? "APIs de kernel liberadas"
                : "Eleve para Standby List e Cache";
            adminHint.FontSize = 10.5;
            adminHint.Foreground = Theme.TextSecondary;
            adminHint.TextWrapping = TextWrapping.Wrap;
            adminStack.Children.Add(adminHint);
            adminPill.Child = adminStack;
            bottomBox.Children.Add(adminPill);

            if (!isAdmin)
            {
                Button btnElevate = Theme.CreateAccentButton("Reiniciar como Admin", Theme.AccentDisk, delegate
                {
                    RestartAsAdministrator();
                });
                btnElevate.Margin = new Thickness(0, 0, 0, 8);
                btnElevate.Padding = new Thickness(10, 7, 10, 7);
                btnElevate.FontSize = 12;
                bottomBox.Children.Add(btnElevate);
            }

            _cbStartWithWindows = Theme.CreateStyledCheckBox("Iniciar com o Windows", "Inicia minimizado na bandeja (como Admin sem UAC via Agendador de Tarefas quando elevado).", false);
            _cbStartWithWindows.FontSize = 11.8;
            _cbStartWithWindows.Margin = new Thickness(2, 0, 2, 8);
            _cbStartWithWindows.Checked += delegate { ToggleStartupSetting(true); };
            _cbStartWithWindows.Unchecked += delegate { ToggleStartupSetting(false); };
            bottomBox.Children.Add(_cbStartWithWindows);

            Button btnTray = Theme.CreateGhostButton("Minimizar para Bandeja", delegate
            {
                Hide();
                ShowTrayBalloon("SystemReduct", "Rodando na bandeja do sistema. Clique duas vezes no icone para abrir.");
            });
            btnTray.FontSize = 11.5;
            bottomBox.Children.Add(btnTray);

            DockPanel.SetDock(bottomBox, Dock.Bottom);
            sideDock.Children.Add(bottomBox);

            // Nav menu
            StackPanel navList = new StackPanel();
            AddNavButton(navList, "overview", "Visao Geral");
            AddNavButton(navList, "ram", "Memoria RAM");
            AddNavButton(navList, "cpu", "CPU & Energia");
            AddNavButton(navList, "processes", "Processos");
            AddNavButton(navList, "rules", "Regras Salvas");
            AddNavButton(navList, "hardware", "Disco, GPU & Rede");
            AddNavButton(navList, "apilog", "Log de APIs (Estudo)");
            sideDock.Children.Add(navList);

            sidebar.Child = sideDock;
            Grid.SetColumn(sidebar, 0);
            root.Children.Add(sidebar);

            // --- MAIN CONTENT AREA ---
            DockPanel mainDock = new DockPanel();
            mainDock.LastChildFill = true;

            // Bottom status bar
            Border statusBar = new Border();
            statusBar.Background = Theme.BgSidebar;
            statusBar.BorderBrush = Theme.BorderSubtle;
            statusBar.BorderThickness = new Thickness(0, 1, 0, 0);
            statusBar.Padding = new Thickness(18, 8, 18, 8);
            _statusBanner = new TextBlock();
            _statusBanner.Text = "Pronto. Todas as chamadas Win32/NT ficam registradas na aba 'Log de APIs (Estudo)'.";
            _statusBanner.FontSize = 12;
            _statusBanner.Foreground = Theme.TextSecondary;
            statusBar.Child = _statusBanner;
            DockPanel.SetDock(statusBar, Dock.Bottom);
            mainDock.Children.Add(statusBar);

            _contentHost = new Grid();
            _contentHost.Margin = new Thickness(22, 18, 22, 16);
            mainDock.Children.Add(_contentHost);

            Grid.SetColumn(mainDock, 1);
            root.Children.Add(mainDock);

            // Constroi todas as telas
            _views["overview"] = BuildOverviewView();
            _views["ram"] = BuildRamView();
            _views["cpu"] = BuildCpuView();
            _views["processes"] = BuildProcessesView();
            _views["rules"] = BuildRulesView();
            _views["hardware"] = BuildHardwareView();
            _views["apilog"] = BuildApiLogView();

            NavigateTo("overview");
            Content = root;
        }

        private void AddNavButton(StackPanel panel, string key, string label)
        {
            Button btn = new Button();
            btn.Content = label;
            btn.HorizontalContentAlignment = HorizontalAlignment.Left;
            btn.Background = System.Windows.Media.Brushes.Transparent;
            btn.Foreground = Theme.TextSecondary;
            btn.BorderThickness = new Thickness(0);
            btn.FontSize = 13.5;
            btn.FontWeight = FontWeights.Medium;
            btn.Padding = new Thickness(12, 10, 12, 10);
            btn.Margin = new Thickness(0, 2, 0, 2);
            btn.Cursor = System.Windows.Input.Cursors.Hand;
            btn.Template = Theme.CreateRoundedButtonTemplate(7);
            btn.Click += delegate { NavigateTo(key); };
            panel.Children.Add(btn);
            _navButtons[key] = btn;
        }

        private void NavigateTo(string key)
        {
            _contentHost.Children.Clear();
            UIElement view;
            if (_views.TryGetValue(key, out view))
            {
                _contentHost.Children.Add(view);
            }

            foreach (KeyValuePair<string, Button> kv in _navButtons)
            {
                bool active = kv.Key == key;
                kv.Value.Background = active ? Theme.BrushFromHex("#1D2A3F") : System.Windows.Media.Brushes.Transparent;
                kv.Value.Foreground = active ? Theme.AccentCpu : Theme.TextSecondary;
                kv.Value.FontWeight = active ? FontWeights.SemiBold : FontWeights.Medium;
            }
        }

        // =========================================================================
        // 1. VISAO GERAL (DASHBOARD)
        // =========================================================================
        private UIElement BuildOverviewView()
        {
            ScrollViewer scroll = new ScrollViewer();
            scroll.VerticalScrollBarVisibility = ScrollBarVisibility.Auto;

            StackPanel root = new StackPanel();

            // Top bar
            DockPanel header = new DockPanel();
            header.Margin = new Thickness(0, 0, 0, 18);

            Button btnOptAll = Theme.CreateAccentButton("Otimizar Tudo Agora", Theme.AccentPrimary, delegate
            {
                RunOptimizeAll();
            });
            DockPanel.SetDock(btnOptAll, Dock.Right);
            header.Children.Add(btnOptAll);

            Button btnQuickRam = Theme.CreateGhostButton("Limpar RAM", delegate
            {
                RunRamClean();
            });
            btnQuickRam.Margin = new Thickness(0, 0, 10, 0);
            DockPanel.SetDock(btnQuickRam, Dock.Right);
            header.Children.Add(btnQuickRam);

            StackPanel titles = new StackPanel();
            titles.Children.Add(Theme.CreateHeading("Visao Geral do Sistema", 22));
            titles.Children.Add(Theme.CreateSubtext("Monitoramento ao vivo de todos os componentes com otimizacao por APIs nativas do Windows.", 12.5));
            header.Children.Add(titles);
            root.Children.Add(header);

            // 1-Click Profiles + Global Hotkeys bar
            StackPanel profStack = new StackPanel();
            DockPanel profTop = new DockPanel();
            _cbGlobalHotkeys = Theme.CreateStyledCheckBox("Atalhos globais (Ctrl+Alt+M / G / E)", "Ctrl+Alt+M: Limpar RAM | Ctrl+Alt+G: Modo Jogo | Ctrl+Alt+E: Modo Economia", true);
            _cbGlobalHotkeys.FontSize = 11.8;
            _cbGlobalHotkeys.Margin = new Thickness(0);
            _cbGlobalHotkeys.VerticalAlignment = VerticalAlignment.Center;
            _cbGlobalHotkeys.Checked += delegate
            {
                if (_hwnd != IntPtr.Zero) RegisterGlobalHotkeys();
                SaveCurrentConfig();
            };
            _cbGlobalHotkeys.Unchecked += delegate
            {
                UnregisterGlobalHotkeys();
                SaveCurrentConfig();
            };
            DockPanel.SetDock(_cbGlobalHotkeys, Dock.Right);
            profTop.Children.Add(_cbGlobalHotkeys);

            profTop.Children.Add(Theme.CreateHeading("Perfis de 1 Clique", 14));
            profStack.Children.Add(profTop);

            Grid profBtns = new Grid { Margin = new Thickness(0, 10, 0, 6) };
            profBtns.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            profBtns.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(10) });
            profBtns.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            profBtns.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(10) });
            profBtns.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            _btnProfileNormal = Theme.CreateGhostButton("Padrao\n(Equilibrado / Normal)", delegate { SwitchSystemProfile(SystemProfile.Normal, false); });
            _btnProfileNormal.Padding = new Thickness(10, 9, 10, 9);
            Grid.SetColumn(_btnProfileNormal, 0);
            profBtns.Children.Add(_btnProfileNormal);

            _btnProfileGame = Theme.CreateGhostButton("Modo Jogo  [Ctrl+Alt+G]\n(Alto Desempenho + RAM + ProBalance)", delegate { SwitchSystemProfile(SystemProfile.Game, false); });
            _btnProfileGame.Padding = new Thickness(10, 9, 10, 9);
            Grid.SetColumn(_btnProfileGame, 2);
            profBtns.Children.Add(_btnProfileGame);

            _btnProfileEco = Theme.CreateGhostButton("Modo Economia  [Ctrl+Alt+E]\n(Menor clock, calor e ventoinha)", delegate { SwitchSystemProfile(SystemProfile.Eco, false); });
            _btnProfileEco.Padding = new Thickness(10, 9, 10, 9);
            Grid.SetColumn(_btnProfileEco, 4);
            profBtns.Children.Add(_btnProfileEco);

            profStack.Children.Add(profBtns);

            _txtProfileDesc = Theme.CreateSubtext("Perfil ativo: Padrao. Use Ctrl+Alt+M a qualquer momento para limpar RAM mesmo na bandeja.", 11.5);
            profStack.Children.Add(_txtProfileDesc);

            Border profCard = Theme.CreateCard(profStack, new Thickness(14));
            profCard.Margin = new Thickness(0, 0, 0, 14);
            root.Children.Add(profCard);
            UpdateProfileButtonsUi();

            // Row 1: CPU & RAM cards (larger)
            Grid row1 = new Grid();
            row1.Margin = new Thickness(0, 0, 0, 14);
            row1.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row1.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(14) });
            row1.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            _cpuGauge = new GaugeControl(92, 8, Theme.AccentCpu, "CPU");
            _cpuSpark = new SparklineCanvas(Theme.ColorFromHex("#38BDF8"), 68);
            _cpuCardSub = Theme.CreateSubtext("Carregando...", 12);
            Border cpuCard = BuildMetricCard("Processador (CPU)", Theme.AccentCpu, _cpuGauge, _cpuSpark, _cpuCardSub, "Abrir CPU", delegate { NavigateTo("cpu"); });
            Grid.SetColumn(cpuCard, 0);
            row1.Children.Add(cpuCard);

            _ramGauge = new GaugeControl(92, 8, Theme.AccentRam, "RAM");
            _ramSpark = new SparklineCanvas(Theme.ColorFromHex("#A78BFA"), 68);
            _ramCardSub = Theme.CreateSubtext("Carregando...", 12);
            Border ramCard = BuildMetricCard("Memoria RAM", Theme.AccentRam, _ramGauge, _ramSpark, _ramCardSub, "Limpar RAM", delegate { RunRamClean(); });
            Grid.SetColumn(ramCard, 2);
            row1.Children.Add(ramCard);

            root.Children.Add(row1);

            // Row 2: Disk, GPU, Network cards
            Grid row2 = new Grid();
            row2.Margin = new Thickness(0, 0, 0, 14);
            row2.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row2.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(14) });
            row2.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row2.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(14) });
            row2.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            _diskGauge = new GaugeControl(78, 7, Theme.AccentDisk, "DISCO");
            _diskSpark = new SparklineCanvas(Theme.ColorFromHex("#F59E0B"), 56);
            _diskCardSub = Theme.CreateSubtext("Carregando...", 11.5);
            Border diskCard = BuildMetricCard("Disco / I/O", Theme.AccentDisk, _diskGauge, _diskSpark, _diskCardSub, "Temp", delegate { RunCleanTemp(); });
            Grid.SetColumn(diskCard, 0);
            row2.Children.Add(diskCard);

            _gpuGauge = new GaugeControl(78, 7, Theme.AccentGpu, "GPU");
            _gpuSpark = new SparklineCanvas(Theme.ColorFromHex("#34D399"), 56);
            _gpuCardSub = Theme.CreateSubtext("Carregando...", 11.5);
            Border gpuCard = BuildMetricCard("Placa de Video", Theme.AccentGpu, _gpuGauge, _gpuSpark, _gpuCardSub, "Detalhes", delegate { NavigateTo("hardware"); });
            Grid.SetColumn(gpuCard, 2);
            row2.Children.Add(gpuCard);

            _netGauge = new GaugeControl(78, 7, Theme.AccentNet, "REDE");
            _netSpark = new SparklineCanvas(Theme.ColorFromHex("#FB7185"), 56);
            _netCardSub = Theme.CreateSubtext("Carregando...", 11.5);
            Border netCard = BuildMetricCard("Rede", Theme.AccentNet, _netGauge, _netSpark, _netCardSub, "Flush DNS", delegate { RunFlushDns(); });
            Grid.SetColumn(netCard, 4);
            row2.Children.Add(netCard);

            root.Children.Add(row2);

            // Educational quick-architecture card
            StackPanel eduStack = new StackPanel();
            eduStack.Children.Add(Theme.CreateHeading("Como este projeto traduz o Mem Reduct para todos os componentes", 14));
            TextBlock eduText = Theme.CreateSubtext(
                "• RAM: NtSetSystemInformation (ntdll.dll) limpa Working Sets, Standby List e System File Cache — exatamente o nucleo do Mem Reduct.\n" +
                "• CPU: Nao se 'limpa' uso de CPU; controla-se com EcoQoS (ProcessPowerThrottling), teto rigido via Job Objects (JobObjectCpuRateControlInformation) e ProBalance.\n" +
                "• Disco & Rede: NtSetInformationProcess(ProcessIoPriority) evita gargalo de SSD/HD em segundo plano, e DnsFlushResolverCache limpa o resolver DNS.",
                12);
            eduText.Margin = new Thickness(0, 8, 0, 0);
            eduText.LineHeight = 20;
            eduStack.Children.Add(eduText);
            root.Children.Add(Theme.CreateCard(eduStack));

            scroll.Content = root;
            return scroll;
        }

        private Border BuildMetricCard(
            string title,
            SolidColorBrush accent,
            GaugeControl gauge,
            SparklineCanvas spark,
            TextBlock subtext,
            string actionLabel,
            RoutedEventHandler actionClick)
        {
            StackPanel sp = new StackPanel();

            DockPanel top = new DockPanel();
            top.Margin = new Thickness(0, 0, 0, 10);

            Button actBtn = Theme.CreateGhostButton(actionLabel, actionClick);
            actBtn.Padding = new Thickness(9, 4, 9, 4);
            actBtn.FontSize = 11;
            DockPanel.SetDock(actBtn, Dock.Right);
            top.Children.Add(actBtn);

            StackPanel titleRow = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            Border dot = new Border
            {
                Width = 9,
                Height = 9,
                CornerRadius = new CornerRadius(5),
                Background = accent,
                Margin = new Thickness(0, 0, 8, 0)
            };
            titleRow.Children.Add(dot);
            titleRow.Children.Add(Theme.CreateHeading(title, 14));
            top.Children.Add(titleRow);
            sp.Children.Add(top);

            DockPanel mid = new DockPanel();
            mid.Margin = new Thickness(0, 0, 0, 10);
            gauge.Margin = new Thickness(0, 0, 14, 0);
            DockPanel.SetDock(gauge, Dock.Left);
            mid.Children.Add(gauge);

            subtext.VerticalAlignment = VerticalAlignment.Center;
            mid.Children.Add(subtext);
            sp.Children.Add(mid);

            Border sparkBox = new Border();
            sparkBox.Background = Theme.BgInput;
            sparkBox.BorderBrush = Theme.BorderSubtle;
            sparkBox.BorderThickness = new Thickness(1);
            sparkBox.CornerRadius = new CornerRadius(6);
            sparkBox.Padding = new Thickness(4, 2, 4, 2);
            sparkBox.Child = spark;
            sp.Children.Add(sparkBox);

            return Theme.CreateCard(sp, new Thickness(14));
        }

        // =========================================================================
        // 2. MEMORIA RAM (ESTILO MEM REDUCT)
        // =========================================================================
        private UIElement BuildRamView()
        {
            ScrollViewer scroll = new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
            StackPanel root = new StackPanel();

            DockPanel header = new DockPanel { Margin = new Thickness(0, 0, 0, 16) };
            Button btnClean = Theme.CreateAccentButton("Limpar Memoria Agora", Theme.AccentRam, delegate { RunRamClean(); });
            DockPanel.SetDock(btnClean, Dock.Right);
            header.Children.Add(btnClean);

            StackPanel titles = new StackPanel();
            titles.Children.Add(Theme.CreateHeading("Reducao de Memoria RAM (Motor estilo Mem Reduct)", 21));
            titles.Children.Add(Theme.CreateSubtext("Selecione quais listas internas do Gerenciador de Memoria do Windows deseja limpar via ntdll.dll.", 12.5));
            header.Children.Add(titles);
            root.Children.Add(header);

            // Live stats + Kernel RAM Breakdown card (estilo Monitor de Recursos / RAMMap)
            StackPanel statsSp = new StackPanel();
            _txtRamLiveDetail = Theme.CreateHeading("RAM Fisica: carregando...", 15);
            statsSp.Children.Add(_txtRamLiveDetail);

            // Barra segmentada proporcional (Em Uso | Modificada | Standby | Livre)
            Border barWrap = new Border
            {
                Height = 18,
                CornerRadius = new CornerRadius(5),
                Background = Theme.BgInput,
                BorderBrush = Theme.BorderSubtle,
                BorderThickness = new Thickness(1),
                Margin = new Thickness(0, 10, 0, 8),
                ClipToBounds = true
            };
            Grid segGrid = new Grid();
            _colRamActive = new ColumnDefinition { Width = new GridLength(50, GridUnitType.Star) };
            _colRamModified = new ColumnDefinition { Width = new GridLength(2, GridUnitType.Star) };
            _colRamStandby = new ColumnDefinition { Width = new GridLength(28, GridUnitType.Star) };
            _colRamFree = new ColumnDefinition { Width = new GridLength(20, GridUnitType.Star) };
            segGrid.ColumnDefinitions.Add(_colRamActive);
            segGrid.ColumnDefinitions.Add(_colRamModified);
            segGrid.ColumnDefinitions.Add(_colRamStandby);
            segGrid.ColumnDefinitions.Add(_colRamFree);

            Border bActive = new Border { Background = Theme.AccentRam, ToolTip = "RAM Ativa (Em Uso)" };
            Grid.SetColumn(bActive, 0);
            segGrid.Children.Add(bActive);

            Border bMod = new Border { Background = Theme.AccentDisk, ToolTip = "Modified Page List (Modificada)" };
            Grid.SetColumn(bMod, 1);
            segGrid.Children.Add(bMod);

            Border bStandby = new Border { Background = Theme.AccentCpu, ToolTip = "Standby List (Em Espera — zerada pela limpeza)" };
            Grid.SetColumn(bStandby, 2);
            segGrid.Children.Add(bStandby);

            Border bFree = new Border { Background = Theme.AccentGpu, ToolTip = "RAM Livre / Zeroed" };
            Grid.SetColumn(bFree, 3);
            segGrid.Children.Add(bFree);

            barWrap.Child = segGrid;
            statsSp.Children.Add(barWrap);

            _txtRamBreakdown = Theme.CreateSubtext("Composicao: carregando listas de memoria...", 12);
            statsSp.Children.Add(_txtRamBreakdown);

            _txtRamKernelStats = Theme.CreateSubtext("Cache / Kernel / Handles / Threads: carregando...", 11.5);
            _txtRamKernelStats.Margin = new Thickness(0, 4, 0, 0);
            statsSp.Children.Add(_txtRamKernelStats);

            _txtRamSessionFreed = Theme.CreateSubtext("Total liberado nesta sessao: 0,0 MB", 12.2);
            _txtRamSessionFreed.Foreground = Theme.AccentGpu;
            _txtRamSessionFreed.Margin = new Thickness(0, 6, 0, 0);
            statsSp.Children.Add(_txtRamSessionFreed);
            Border statsCard = Theme.CreateCard(statsSp);
            statsCard.Margin = new Thickness(0, 0, 0, 14);
            root.Children.Add(statsCard);

            // Checkboxes card
            StackPanel optSp = new StackPanel();
            optSp.Children.Add(Theme.CreateHeading("Areas de Memoria (NtSetSystemInformation)", 14.5));
            TextBlock warn = Theme.CreateSubtext("Dica: Working Sets + System File Cache + Standby List + Combine Memory sao a combinacao padrao recomendada.", 11.5);
            warn.Margin = new Thickness(0, 4, 0, 10);
            optSp.Children.Add(warn);

            _cbWorkingSets = Theme.CreateStyledCheckBox("Working Sets (MemoryEmptyWorkingSets + EmptyWorkingSet)", "Remove paginas inativas dos conjuntos de trabalho dos processos (funciona parcialmente mesmo sem Admin).", true);
            _cbFileCache = Theme.CreateStyledCheckBox("System File Cache (SystemFileCacheInformation)", "Reduz o cache de arquivos em RAM mantido pelo kernel (requer Admin + SeIncreaseQuotaPrivilege).", true);
            _cbStandby = Theme.CreateStyledCheckBox("Standby List (MemoryPurgeStandbyList)", "Descarta paginas em espera prontas para reuso (requer Admin + SeProfileSingleProcessPrivilege).", true);
            _cbLowStandby = Theme.CreateStyledCheckBox("Standby List sem prioridade (MemoryPurgeLowPriorityStandbyList)", "Alternativa mais suave: limpa apenas paginas de prioridade 0 (use se desmarcar Standby List completa).", false);
            _cbModified = Theme.CreateStyledCheckBox("Modified Page List (MemoryFlushModifiedList — grava no disco)", "Forca gravacao de paginas modificadas para o disco antes de libera-las. Pode causar leve pico de disco.", false);
            _cbCombine = Theme.CreateStyledCheckBox("Combine Memory Lists (SystemCombinePhysicalMemoryInformation)", "Mescla paginas fisicas identicas na RAM (Windows 10/11).", true);
            _cbRegistry = Theme.CreateStyledCheckBox("Registry Cache (SystemRegistryReconciliationInformation)", "Limpa cache do Registro do Windows (Windows 8.1+).", true);

            optSp.Children.Add(_cbWorkingSets);
            optSp.Children.Add(_cbFileCache);
            optSp.Children.Add(_cbStandby);
            optSp.Children.Add(_cbLowStandby);
            optSp.Children.Add(_cbModified);
            optSp.Children.Add(_cbCombine);
            optSp.Children.Add(_cbRegistry);

            RoutedEventHandler onRamOptionChanged = delegate { SaveCurrentConfig(); };
            _cbWorkingSets.Checked += onRamOptionChanged;
            _cbWorkingSets.Unchecked += onRamOptionChanged;
            _cbFileCache.Checked += onRamOptionChanged;
            _cbFileCache.Unchecked += onRamOptionChanged;
            _cbStandby.Checked += onRamOptionChanged;
            _cbStandby.Unchecked += onRamOptionChanged;
            _cbLowStandby.Checked += onRamOptionChanged;
            _cbLowStandby.Unchecked += onRamOptionChanged;
            _cbModified.Checked += onRamOptionChanged;
            _cbModified.Unchecked += onRamOptionChanged;
            _cbCombine.Checked += onRamOptionChanged;
            _cbCombine.Unchecked += onRamOptionChanged;
            _cbRegistry.Checked += onRamOptionChanged;
            _cbRegistry.Unchecked += onRamOptionChanged;

            Border optCard = Theme.CreateCard(optSp);
            optCard.Margin = new Thickness(0, 0, 0, 14);
            root.Children.Add(optCard);

            // Auto-clean card
            StackPanel autoSp = new StackPanel();
            autoSp.Children.Add(Theme.CreateHeading("Limpeza Automatica por Limite", 14.5));
            _cbAutoCleanRam = Theme.CreateStyledCheckBox("Ativar limpeza automatica quando o uso de RAM ultrapassar o limite abaixo (cooldown de 60s)", null, false);
            _cbAutoCleanRam.Checked += onRamOptionChanged;
            _cbAutoCleanRam.Unchecked += onRamOptionChanged;
            autoSp.Children.Add(_cbAutoCleanRam);

            DockPanel sliderRow = new DockPanel { Margin = new Thickness(0, 8, 0, 0) };
            _txtAutoRamLabel = Theme.CreateHeading("80%", 14);
            _txtAutoRamLabel.Width = 54;
            DockPanel.SetDock(_txtAutoRamLabel, Dock.Right);
            sliderRow.Children.Add(_txtAutoRamLabel);

            _sliderAutoRam = new Slider { Minimum = 50, Maximum = 95, Value = 80, TickFrequency = 5, IsSnapToTickEnabled = true, VerticalAlignment = VerticalAlignment.Center };
            _sliderAutoRam.ValueChanged += delegate
            {
                _txtAutoRamLabel.Text = string.Format("{0:F0}%", _sliderAutoRam.Value);
                SaveCurrentConfig();
            };
            sliderRow.Children.Add(_sliderAutoRam);
            autoSp.Children.Add(sliderRow);

            root.Children.Add(Theme.CreateCard(autoSp));

            scroll.Content = root;
            return scroll;
        }

        // =========================================================================
        // 3. CPU & ENERGIA ("CPU REDUCT")
        // =========================================================================
        private UIElement BuildCpuView()
        {
            ScrollViewer scroll = new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
            StackPanel root = new StackPanel();

            DockPanel header = new DockPanel { Margin = new Thickness(0, 0, 0, 16) };
            Button btnMassEco = Theme.CreateAccentButton("EcoQoS em Apps de 2o Plano", Theme.AccentCpu, delegate
            {
                int n = _cpuReducer.OptimizeBackgroundCpu(_latestProcesses);
                SetStatus(string.Format("CPU: {0} processo(s) em segundo plano colocados em Modo Eficiencia (EcoQoS).", n));
                TriggerCaptureAsync();
            });
            DockPanel.SetDock(btnMassEco, Dock.Right);
            header.Children.Add(btnMassEco);

            StackPanel titles = new StackPanel();
            titles.Children.Add(Theme.CreateHeading("CPU & Gerenciamento de Energia (CPU Reduct)", 21));
            titles.Children.Add(Theme.CreateSubtext("Controle de picos em segundo plano (ProBalance), Modo Eficiencia (EcoQoS) e Planos de Energia.", 12.5));
            header.Children.Add(titles);
            root.Children.Add(header);

            // Per-Core CPU & Frequency Telemetry card (NtQuerySystemInformation + CallNtPowerInformation)
            StackPanel coresSp = new StackPanel();
            DockPanel coreHead = new DockPanel();
            _txtCpuFreqStats = Theme.CreateSubtext("Clock: -- MHz", 12);
            _txtCpuFreqStats.VerticalAlignment = VerticalAlignment.Center;
            DockPanel.SetDock(_txtCpuFreqStats, Dock.Right);
            coreHead.Children.Add(_txtCpuFreqStats);
            coreHead.Children.Add(Theme.CreateHeading("Telemetria por Nucleo Logico & Frequencia", 15));
            coresSp.Children.Add(coreHead);

            _coreBarsPanel = new WrapPanel { Margin = new Thickness(0, 10, 0, 0) };
            int coreCount = Math.Max(1, Environment.ProcessorCount);
            _coreBars.Clear();
            _coreLabels.Clear();
            for (int i = 0; i < coreCount; i++)
            {
                StackPanel cell = new StackPanel { Width = 148, Margin = new Thickness(0, 0, 12, 8) };
                TextBlock lbl = new TextBlock
                {
                    Text = string.Format("Core {0}: 0%", i),
                    FontFamily = Theme.FontMono,
                    FontSize = 11.5,
                    Foreground = Theme.TextSecondary,
                    Margin = new Thickness(0, 0, 0, 3)
                };
                ProgressBar bar = new ProgressBar
                {
                    Height = 8,
                    Minimum = 0,
                    Maximum = 100,
                    Value = 0,
                    Foreground = Theme.AccentCpu,
                    Background = Theme.BgInput,
                    BorderThickness = new Thickness(0)
                };
                cell.Children.Add(lbl);
                cell.Children.Add(bar);
                _coreLabels.Add(lbl);
                _coreBars.Add(bar);
                _coreBarsPanel.Children.Add(cell);
            }
            coresSp.Children.Add(_coreBarsPanel);
            Border coresCard = Theme.CreateCard(coresSp);
            coresCard.Margin = new Thickness(0, 0, 0, 14);
            root.Children.Add(coresCard);

            // ProBalance card
            StackPanel pbSp = new StackPanel();
            pbSp.Children.Add(Theme.CreateHeading("ProBalance Automatico (Protecao de Responsividade)", 15));
            TextBlock pbDesc = Theme.CreateSubtext(
                "Monitora processos em segundo plano. Se algum ultrapassar o limite de CPU configurado, reduz temporariamente a prioridade para BelowNormal (nunca toca na janela que voce esta usando nem em processos criticos do Windows) e restaura quando o pico passar.",
                12);
            pbDesc.Margin = new Thickness(0, 6, 0, 10);
            pbSp.Children.Add(pbDesc);

            _cbProBalance = Theme.CreateStyledCheckBox("Ativar ProBalance Automatico", null, false);
            _cbProBalance.Checked += delegate
            {
                _cpuReducer.ProBalanceEnabled = true;
                if (!_isLoadingConfig)
                {
                    SaveCurrentConfig();
                    SetStatus("ProBalance ATIVADO (limite: " + _cpuReducer.ProBalanceThresholdPercent.ToString("F0") + "% CPU).");
                }
            };
            _cbProBalance.Unchecked += delegate
            {
                _cpuReducer.ProBalanceEnabled = false;
                if (!_isLoadingConfig)
                {
                    _cpuReducer.RestoreAllProBalance();
                    SaveCurrentConfig();
                    SetStatus("ProBalance desativado; prioridades restauradas.");
                }
            };
            pbSp.Children.Add(_cbProBalance);

            DockPanel pbRow = new DockPanel { Margin = new Thickness(0, 8, 0, 8) };
            _txtProBalanceLabel = Theme.CreateHeading("Limite: 22%", 13.5);
            _txtProBalanceLabel.Width = 105;
            DockPanel.SetDock(_txtProBalanceLabel, Dock.Right);
            pbRow.Children.Add(_txtProBalanceLabel);

            _sliderProBalance = new Slider { Minimum = 10, Maximum = 60, Value = 22, TickFrequency = 2, IsSnapToTickEnabled = true, VerticalAlignment = VerticalAlignment.Center };
            _sliderProBalance.ValueChanged += delegate
            {
                _cpuReducer.ProBalanceThresholdPercent = _sliderProBalance.Value;
                _txtProBalanceLabel.Text = string.Format("Limite: {0:F0}%", _sliderProBalance.Value);
                SaveCurrentConfig();
            };
            pbRow.Children.Add(_sliderProBalance);
            pbSp.Children.Add(pbRow);

            _txtProBalanceStatus = Theme.CreateSubtext("Processos atualmente contidos pelo ProBalance: 0", 12);
            pbSp.Children.Add(_txtProBalanceStatus);

            Border pbCard = Theme.CreateCard(pbSp);
            pbCard.Margin = new Thickness(0, 0, 0, 14);
            root.Children.Add(pbCard);

            // Power Plans card
            StackPanel pwrSp = new StackPanel();
            pwrSp.Children.Add(Theme.CreateHeading("Planos de Energia do Windows (powrprof.dll)", 15));
            _txtCpuPowerActive = Theme.CreateSubtext("Plano ativo: detectando...", 12.5);
            _txtCpuPowerActive.Margin = new Thickness(0, 4, 0, 12);
            pwrSp.Children.Add(_txtCpuPowerActive);

            Grid pwrGrid = new Grid();
            pwrGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            pwrGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(12) });
            pwrGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            pwrGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(12) });
            pwrGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            _btnPowerSaver = Theme.CreateGhostButton("Economia de Energia\n(Reduz clock e calor)", delegate
            {
                if (_cpuReducer.SwitchPowerPlan(PowerApi.PowerSaverGuid))
                    SetStatus("Plano alterado para Economia de Energia.");
                TriggerCaptureAsync();
            });
            _btnPowerSaver.Padding = new Thickness(12, 14, 12, 14);
            Grid.SetColumn(_btnPowerSaver, 0);
            pwrGrid.Children.Add(_btnPowerSaver);

            _btnPowerBalanced = Theme.CreateGhostButton("Equilibrado\n(Padrao recomendado)", delegate
            {
                if (_cpuReducer.SwitchPowerPlan(PowerApi.BalancedGuid))
                    SetStatus("Plano alterado para Equilibrado.");
                TriggerCaptureAsync();
            });
            _btnPowerBalanced.Padding = new Thickness(12, 14, 12, 14);
            Grid.SetColumn(_btnPowerBalanced, 2);
            pwrGrid.Children.Add(_btnPowerBalanced);

            _btnPowerHigh = Theme.CreateGhostButton("Alto Desempenho\n(Clock maximo / jogos)", delegate
            {
                if (_cpuReducer.SwitchPowerPlan(PowerApi.HighPerformanceGuid))
                    SetStatus("Plano alterado para Alto Desempenho.");
                TriggerCaptureAsync();
            });
            _btnPowerHigh.Padding = new Thickness(12, 14, 12, 14);
            Grid.SetColumn(_btnPowerHigh, 4);
            pwrGrid.Children.Add(_btnPowerHigh);

            pwrSp.Children.Add(pwrGrid);
            Border pwrCard = Theme.CreateCard(pwrSp);
            pwrCard.Margin = new Thickness(0, 0, 0, 14);
            root.Children.Add(pwrCard);

            // Tip card pointing to Processes tab for Job Objects
            StackPanel tipSp = new StackPanel();
            tipSp.Children.Add(Theme.CreateHeading("Quer limitar um app especifico a no maximo 20% ou 40% de CPU?", 14));
            TextBlock tipTxt = Theme.CreateSubtext("Va na aba 'Processos', selecione o aplicativo e clique em 'Cap 20%' ou 'Cap 40%'. O SystemReduct cria um Windows Job Object (JobObjectCpuRateControlInformation) que aplica o teto diretamente no agendador do kernel.", 12);
            tipTxt.Margin = new Thickness(0, 6, 0, 10);
            tipSp.Children.Add(tipTxt);
            Button goProcs = Theme.CreateGhostButton("Ir para Processos ->", delegate { NavigateTo("processes"); });
            goProcs.HorizontalAlignment = HorizontalAlignment.Left;
            tipSp.Children.Add(goProcs);
            root.Children.Add(Theme.CreateCard(tipSp));

            scroll.Content = root;
            return scroll;
        }

        // =========================================================================
        // 4. PROCESSOS (CONTROLE GRANULAR: JOB OBJECTS, ECOQOS, I/O, RAM)
        // =========================================================================
        private UIElement BuildProcessesView()
        {
            DockPanel root = new DockPanel { LastChildFill = true };

            // Top bar
            StackPanel top = new StackPanel { Margin = new Thickness(0, 0, 0, 12) };
            top.Children.Add(Theme.CreateHeading("Controle de Processos (CPU Cap, EcoQoS, I/O e RAM)", 20));

            DockPanel filterRow = new DockPanel { Margin = new Thickness(0, 10, 0, 0) };
            _txtProcCount = Theme.CreateSubtext("0 processos", 12);
            _txtProcCount.VerticalAlignment = VerticalAlignment.Center;
            DockPanel.SetDock(_txtProcCount, Dock.Right);
            filterRow.Children.Add(_txtProcCount);

            _cbHideSystem = Theme.CreateStyledCheckBox("Ocultar processos criticos do Windows", null, true);
            _cbHideSystem.Margin = new Thickness(14, 0, 14, 0);
            _cbHideSystem.VerticalAlignment = VerticalAlignment.Center;
            _cbHideSystem.Checked += delegate { RefreshProcessGrid(); SaveCurrentConfig(); };
            _cbHideSystem.Unchecked += delegate { RefreshProcessGrid(); SaveCurrentConfig(); };
            DockPanel.SetDock(_cbHideSystem, Dock.Right);
            filterRow.Children.Add(_cbHideSystem);

            _cmbProcSort = new ComboBox();
            _cmbProcSort.Width = 132;
            _cmbProcSort.Margin = new Thickness(10, 0, 0, 0);
            _cmbProcSort.Padding = new Thickness(8, 5, 8, 5);
            _cmbProcSort.FontSize = 12;
            _cmbProcSort.Items.Add("Ordenar: CPU");
            _cmbProcSort.Items.Add("Ordenar: RAM");
            _cmbProcSort.Items.Add("Ordenar: Disco I/O");
            _cmbProcSort.SelectedIndex = 0;
            _cmbProcSort.SelectionChanged += delegate { RefreshProcessGrid(); };
            DockPanel.SetDock(_cmbProcSort, Dock.Right);
            filterRow.Children.Add(_cmbProcSort);

            _txtProcFilter = new TextBox();
            _txtProcFilter.Background = Theme.BgInput;
            _txtProcFilter.Foreground = Theme.TextPrimary;
            _txtProcFilter.CaretBrush = Theme.TextPrimary;
            _txtProcFilter.BorderBrush = Theme.BorderStrong;
            _txtProcFilter.BorderThickness = new Thickness(1);
            _txtProcFilter.Padding = new Thickness(10, 6, 10, 6);
            _txtProcFilter.FontSize = 13;
            _txtProcFilter.ToolTip = "Digite o nome ou PID do processo para filtrar...";
            _txtProcFilter.TextChanged += delegate { RefreshProcessGrid(); };
            filterRow.Children.Add(_txtProcFilter);

            top.Children.Add(filterRow);
            DockPanel.SetDock(top, Dock.Top);
            root.Children.Add(top);

            // Bottom Action Bar
            WrapPanel actions = new WrapPanel { Margin = new Thickness(0, 12, 0, 0) };

            actions.Children.Add(WrapMargin(Theme.CreateAccentButton("EcoQoS ON/OFF", Theme.AccentCpu, delegate
            {
                ProcessItem p = GetSelectedProcess();
                if (p == null) return;
                bool target = !p.EcoQoS;
                if (_cpuReducer.SetEfficiencyMode(p.Pid, p.Name, target))
                    SetStatus(string.Format("EcoQoS {0} em {1} (#{2}).", target ? "ATIVADO" : "DESATIVADO", p.Name, p.Pid));
                TriggerCaptureAsync();
            })));

            actions.Children.Add(WrapMargin(Theme.CreateGhostButton("Cap CPU 20%", delegate { ApplySelectedCpuCap(20); })));
            actions.Children.Add(WrapMargin(Theme.CreateGhostButton("Cap CPU 40%", delegate { ApplySelectedCpuCap(40); })));
            actions.Children.Add(WrapMargin(Theme.CreateGhostButton("Cap CPU 60%", delegate { ApplySelectedCpuCap(60); })));
            actions.Children.Add(WrapMargin(Theme.CreateGhostButton("Remover Cap", delegate { ApplySelectedCpuCap(0); })));

            actions.Children.Add(WrapMargin(Theme.CreateGhostButton("50% Nucleos", delegate
            {
                ProcessItem p = GetSelectedProcess();
                if (p == null) return;
                if (_cpuReducer.SetAffinityMask(p.Pid, p.Name, true))
                    SetStatus("Afinidade de " + p.Name + " limitada a metade dos nucleos.");
            })));

            actions.Children.Add(WrapMargin(Theme.CreateGhostButton("Todos Nucleos", delegate
            {
                ProcessItem p = GetSelectedProcess();
                if (p == null) return;
                if (_cpuReducer.SetAffinityMask(p.Pid, p.Name, false))
                    SetStatus("Afinidade de " + p.Name + " restaurada para todos os nucleos.");
            })));

            actions.Children.Add(WrapMargin(Theme.CreateAccentButton("Reduzir RAM", Theme.AccentRam, delegate
            {
                ProcessItem p = GetSelectedProcess();
                if (p == null) return;
                if (_memoryReducer.TrimSingleProcess(p.Pid, p.Name))
                    SetStatus("Working Set reduzido em " + p.Name + " (#" + p.Pid + ").");
                TriggerCaptureAsync();
            })));

            actions.Children.Add(WrapMargin(Theme.CreateAccentButton("I/O Disco Baixo", Theme.AccentDisk, delegate
            {
                ProcessItem p = GetSelectedProcess();
                if (p == null) return;
                int target = p.LowIo ? NtApi.IoPriorityNormal : NtApi.IoPriorityVeryLow;
                if (_diskNetReducer.SetProcessIoPriority(p.Pid, p.Name, target))
                    SetStatus(string.Format("Prioridade de I/O de {0} definida para {1}.", p.Name, target == NtApi.IoPriorityVeryLow ? "VeryLow" : "Normal"));
                TriggerCaptureAsync();
            })));

            actions.Children.Add(WrapMargin(Theme.CreateAccentButton("Salvar Regra Permanente", Theme.AccentSuccess, delegate
            {
                SaveSelectedProcessAsRule();
            })));

            Border actionCard = Theme.CreateCard(actions, new Thickness(10));
            DockPanel.SetDock(actionCard, Dock.Bottom);
            root.Children.Add(actionCard);

            // DataGrid
            _procGrid = new DataGrid();
            Theme.ApplyDarkDataGridStyle(_procGrid);
            _procGrid.Columns.Add(new DataGridTextColumn { Header = "PID", Binding = new Binding("Pid"), Width = 72 });
            _procGrid.Columns.Add(new DataGridTextColumn { Header = "Processo", Binding = new Binding("Name"), Width = new DataGridLength(1, DataGridLengthUnitType.Star) });
            _procGrid.Columns.Add(new DataGridTextColumn { Header = "CPU %", Binding = new Binding("CpuPercent") { StringFormat = "{0:F1}%" }, Width = 72 });
            _procGrid.Columns.Add(new DataGridTextColumn { Header = "RAM (MB)", Binding = new Binding("RamMb") { StringFormat = "{0:F1}" }, Width = 86 });
            _procGrid.Columns.Add(new DataGridTextColumn { Header = "Disco I/O", Binding = new Binding("DiskIoText"), Width = 88 });
            _procGrid.Columns.Add(new DataGridTextColumn { Header = "Prioridade", Binding = new Binding("PriorityText"), Width = 112 });
            _procGrid.Columns.Add(new DataGridTextColumn { Header = "Controles Ativos", Binding = new Binding("StatusBadges"), Width = 175 });

            root.Children.Add(_procGrid);
            return root;
        }

        private UIElement WrapMargin(FrameworkElement el)
        {
            el.Margin = new Thickness(0, 3, 8, 3);
            return el;
        }

        private ProcessItem GetSelectedProcess()
        {
            ProcessItem p = _procGrid.SelectedItem as ProcessItem;
            if (p == null)
            {
                SetStatus("Selecione um processo na tabela primeiro.");
            }
            return p;
        }

        private void ApplySelectedCpuCap(int percent)
        {
            ProcessItem p = GetSelectedProcess();
            if (p == null) return;
            if (percent <= 0)
            {
                _cpuReducer.RemoveCpuCap(p.Pid, p.Name);
                SetStatus("Limite de CPU removido de " + p.Name + ".");
            }
            else if (_cpuReducer.SetCpuCap(p.Pid, p.Name, percent))
            {
                SetStatus(string.Format("Job Object ativo: {0} (#{1}) limitado a no maximo {2}% de CPU.", p.Name, p.Pid, percent));
            }
            TriggerCaptureAsync();
        }

        // =========================================================================
        // 4B. REGRAS SALVAS (PERSISTENCIA EM JSON + APLICACAO AUTOMATICA)
        // =========================================================================
        private UIElement BuildRulesView()
        {
            DockPanel root = new DockPanel { LastChildFill = true };

            // Header
            StackPanel top = new StackPanel { Margin = new Thickness(0, 0, 0, 12) };
            DockPanel headRow = new DockPanel();

            Button btnOpenFolder = Theme.CreateGhostButton("Abrir pasta do JSON", delegate
            {
                try
                {
                    if (!System.IO.Directory.Exists(_configService.ConfigDirectory))
                        System.IO.Directory.CreateDirectory(_configService.ConfigDirectory);
                    Process.Start("explorer.exe", _configService.ConfigDirectory);
                }
                catch (Exception ex)
                {
                    SetStatus("Nao foi possivel abrir pasta: " + ex.Message);
                }
            });
            DockPanel.SetDock(btnOpenFolder, Dock.Right);
            headRow.Children.Add(btnOpenFolder);

            StackPanel titles = new StackPanel();
            titles.Children.Add(Theme.CreateHeading("Regras Permanentes por Processo (JSON)", 20));
            titles.Children.Add(Theme.CreateSubtext("Salvas em %AppData%\\SystemReduct\\config.json e reaplicadas automaticamente sempre que o processo abrir.", 12.2));
            headRow.Children.Add(titles);
            top.Children.Add(headRow);

            // Auto-apply toggle & status
            DockPanel statusRow = new DockPanel { Margin = new Thickness(0, 10, 0, 10) };
            _txtRulesStatus = Theme.CreateSubtext("0 regra(s) ativa(s) • 0 instancia(s) controlada(s)", 12);
            _txtRulesStatus.VerticalAlignment = VerticalAlignment.Center;
            DockPanel.SetDock(_txtRulesStatus, Dock.Right);
            statusRow.Children.Add(_txtRulesStatus);

            _cbAutoApplyRules = Theme.CreateStyledCheckBox("Aplicar regras automaticamente em processos ativos e recem-abertos", null, true);
            _cbAutoApplyRules.Checked += delegate
            {
                _ruleEngine.Enabled = true;
                SaveCurrentConfig();
                if (!_isLoadingConfig) SetStatus("Motor de regras permanentes ATIVADO.");
                TriggerCaptureAsync();
            };
            _cbAutoApplyRules.Unchecked += delegate
            {
                _ruleEngine.Enabled = false;
                SaveCurrentConfig();
                if (!_isLoadingConfig) SetStatus("Motor de regras permanentes PAUSADO.");
                TriggerCaptureAsync();
            };
            statusRow.Children.Add(_cbAutoApplyRules);
            top.Children.Add(statusRow);

            // Quick Add / Edit Rule Form
            StackPanel formStack = new StackPanel();
            formStack.Children.Add(Theme.CreateHeading("Adicionar ou Editar Regra", 13.5));

            Grid rowInputs = new Grid { Margin = new Thickness(0, 8, 0, 8) };
            rowInputs.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.4, GridUnitType.Star) });
            rowInputs.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(12) });
            rowInputs.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(180) });
            rowInputs.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(12) });
            rowInputs.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            StackPanel nameCol = new StackPanel();
            nameCol.Children.Add(Theme.CreateSubtext("Nome do processo (ex: chrome, discord, Code)", 11));
            _txtRuleProcessName = new TextBox();
            _txtRuleProcessName.Background = Theme.BgInput;
            _txtRuleProcessName.Foreground = Theme.TextPrimary;
            _txtRuleProcessName.CaretBrush = Theme.TextPrimary;
            _txtRuleProcessName.BorderBrush = Theme.BorderStrong;
            _txtRuleProcessName.BorderThickness = new Thickness(1);
            _txtRuleProcessName.Padding = new Thickness(10, 6, 10, 6);
            _txtRuleProcessName.Margin = new Thickness(0, 4, 0, 0);
            _txtRuleProcessName.FontSize = 13;
            nameCol.Children.Add(_txtRuleProcessName);
            Grid.SetColumn(nameCol, 0);
            rowInputs.Children.Add(nameCol);

            StackPanel capCol = new StackPanel();
            capCol.Children.Add(Theme.CreateSubtext("Limite de CPU (Job Object)", 11));
            _cmbRuleCpuCap = new ComboBox();
            _cmbRuleCpuCap.Margin = new Thickness(0, 4, 0, 0);
            _cmbRuleCpuCap.Padding = new Thickness(8, 6, 8, 6);
            _cmbRuleCpuCap.FontSize = 12.5;
            _cmbRuleCpuCap.Items.Add("Sem limite");
            _cmbRuleCpuCap.Items.Add("15%");
            _cmbRuleCpuCap.Items.Add("20%");
            _cmbRuleCpuCap.Items.Add("30%");
            _cmbRuleCpuCap.Items.Add("40%");
            _cmbRuleCpuCap.Items.Add("50%");
            _cmbRuleCpuCap.Items.Add("60%");
            _cmbRuleCpuCap.Items.Add("75%");
            _cmbRuleCpuCap.SelectedIndex = 0;
            capCol.Children.Add(_cmbRuleCpuCap);
            Grid.SetColumn(capCol, 2);
            rowInputs.Children.Add(capCol);

            Button btnSaveRule = Theme.CreateAccentButton("Salvar Regra", Theme.AccentSuccess, delegate
            {
                SaveRuleFromForm();
            });
            btnSaveRule.VerticalAlignment = VerticalAlignment.Bottom;
            Grid.SetColumn(btnSaveRule, 4);
            rowInputs.Children.Add(btnSaveRule);

            formStack.Children.Add(rowInputs);

            WrapPanel optsRow = new WrapPanel();
            _cbRuleEco = Theme.CreateStyledCheckBox("Modo Eficiencia (EcoQoS)", null, true);
            _cbRuleEco.Margin = new Thickness(0, 2, 18, 2);
            _cbRuleLowIo = Theme.CreateStyledCheckBox("I/O de Disco Muito Baixo", null, false);
            _cbRuleLowIo.Margin = new Thickness(0, 2, 18, 2);
            _cbRuleHalfCores = Theme.CreateStyledCheckBox("Restringir a 50% dos Nucleos", null, false);
            _cbRuleHalfCores.Margin = new Thickness(0, 2, 18, 2);
            _cbRuleTrimRam = Theme.CreateStyledCheckBox("Reduzir RAM ao abrir (Working Set)", null, false);
            _cbRuleTrimRam.Margin = new Thickness(0, 2, 0, 2);
            optsRow.Children.Add(_cbRuleEco);
            optsRow.Children.Add(_cbRuleLowIo);
            optsRow.Children.Add(_cbRuleHalfCores);
            optsRow.Children.Add(_cbRuleTrimRam);
            formStack.Children.Add(optsRow);

            top.Children.Add(Theme.CreateCard(formStack, new Thickness(14)));
            DockPanel.SetDock(top, Dock.Top);
            root.Children.Add(top);

            // Bottom action buttons for selected rule
            WrapPanel ruleActions = new WrapPanel { Margin = new Thickness(0, 12, 0, 0) };
            ruleActions.Children.Add(WrapMargin(Theme.CreateAccentButton("Aplicar Regras Agora", Theme.AccentCpu, delegate
            {
                int count = _ruleEngine.Enforce(_latestProcesses, _cpuReducer, _diskNetReducer, _memoryReducer, true);
                SetStatus(string.Format("Regras aplicadas em {0} instancia(s) em execucao.", count));
                RefreshRulesGrid();
                TriggerCaptureAsync();
            })));

            ruleActions.Children.Add(WrapMargin(Theme.CreateGhostButton("Ativar / Pausar Selecionada", delegate
            {
                ProcessRule sel = _rulesGrid.SelectedItem as ProcessRule;
                if (sel == null) { SetStatus("Selecione uma regra na tabela."); return; }
                if (_ruleEngine.ToggleRule(sel.ProcessName, _latestProcesses, _cpuReducer, _diskNetReducer))
                {
                    SaveCurrentConfig();
                    RefreshRulesGrid();
                    SetStatus("Regra '" + sel.ProcessName + "' alternada e salva no JSON.");
                    TriggerCaptureAsync();
                }
            })));

            ruleActions.Children.Add(WrapMargin(Theme.CreateAccentButton("Excluir Regra (e Reverter)", Theme.AccentDanger, delegate
            {
                ProcessRule sel = _rulesGrid.SelectedItem as ProcessRule;
                if (sel == null) { SetStatus("Selecione uma regra na tabela para excluir."); return; }
                if (_ruleEngine.DeleteRule(sel.ProcessName, _latestProcesses, _cpuReducer, _diskNetReducer))
                {
                    SaveCurrentConfig();
                    RefreshRulesGrid();
                    SetStatus("Regra '" + sel.ProcessName + "' excluida e processos revertidos.");
                    TriggerCaptureAsync();
                }
            })));

            Border ruleActCard = Theme.CreateCard(ruleActions, new Thickness(10));
            DockPanel.SetDock(ruleActCard, Dock.Bottom);
            root.Children.Add(ruleActCard);

            // Rules DataGrid
            _rulesGrid = new DataGrid();
            Theme.ApplyDarkDataGridStyle(_rulesGrid);
            _rulesGrid.Columns.Add(new DataGridTextColumn { Header = "Processo", Binding = new Binding("ProcessName"), Width = 170 });
            _rulesGrid.Columns.Add(new DataGridTextColumn { Header = "Estado", Binding = new Binding("EnabledText"), Width = 84 });
            _rulesGrid.Columns.Add(new DataGridTextColumn { Header = "CPU Cap", Binding = new Binding("CpuCapText"), Width = 86 });
            _rulesGrid.Columns.Add(new DataGridTextColumn { Header = "Acoes Configuradas", Binding = new Binding("Summary"), Width = new DataGridLength(1, DataGridLengthUnitType.Star) });
            _rulesGrid.SelectionChanged += delegate
            {
                ProcessRule sel = _rulesGrid.SelectedItem as ProcessRule;
                if (sel != null) LoadRuleIntoForm(sel);
            };

            root.Children.Add(_rulesGrid);
            return root;
        }

        private void LoadRuleIntoForm(ProcessRule rule)
        {
            _txtRuleProcessName.Text = rule.ProcessName;
            _cbRuleEco.IsChecked = rule.EcoQoS;
            _cbRuleLowIo.IsChecked = rule.LowIoPriority;
            _cbRuleHalfCores.IsChecked = rule.HalfCoresAffinity;
            _cbRuleTrimRam.IsChecked = rule.AutoTrimRam;
            SelectCpuCapCombo(rule.CpuCapPercent);
        }

        private void SelectCpuCapCombo(int percent)
        {
            if (percent <= 0)
            {
                _cmbRuleCpuCap.SelectedIndex = 0;
                return;
            }
            string target = percent + "%";
            for (int i = 0; i < _cmbRuleCpuCap.Items.Count; i++)
            {
                if (string.Equals(_cmbRuleCpuCap.Items[i].ToString(), target, StringComparison.OrdinalIgnoreCase))
                {
                    _cmbRuleCpuCap.SelectedIndex = i;
                    return;
                }
            }
            _cmbRuleCpuCap.Items.Add(target);
            _cmbRuleCpuCap.SelectedIndex = _cmbRuleCpuCap.Items.Count - 1;
        }

        private int ParseCpuCapCombo()
        {
            object sel = _cmbRuleCpuCap.SelectedItem;
            if (sel == null) return 0;
            string txt = sel.ToString().Trim();
            if (!txt.EndsWith("%")) return 0;
            int val;
            if (int.TryParse(txt.Substring(0, txt.Length - 1), out val)) return val;
            return 0;
        }

        private void SaveRuleFromForm()
        {
            ProcessRule rule = new ProcessRule();
            rule.ProcessName = ConfigService.NormalizeProcessName(_txtRuleProcessName.Text);
            rule.Enabled = true;
            rule.EcoQoS = _cbRuleEco.IsChecked == true;
            rule.LowIoPriority = _cbRuleLowIo.IsChecked == true;
            rule.HalfCoresAffinity = _cbRuleHalfCores.IsChecked == true;
            rule.AutoTrimRam = _cbRuleTrimRam.IsChecked == true;
            rule.CpuCapPercent = ParseCpuCapCombo();

            if (!rule.EcoQoS && !rule.LowIoPriority && !rule.HalfCoresAffinity && !rule.AutoTrimRam && rule.CpuCapPercent <= 0)
            {
                SetStatus("Marque pelo menos uma acao (EcoQoS, CPU Cap, I/O Baixo, Nucleos ou Trim RAM).");
                return;
            }

            string err;
            if (!_ruleEngine.UpsertRule(rule, out err))
            {
                SetStatus(err);
                return;
            }

            SaveCurrentConfig();
            int applied = _ruleEngine.Enforce(_latestProcesses, _cpuReducer, _diskNetReducer, _memoryReducer, false);
            RefreshRulesGrid();
            SetStatus(string.Format("Regra salva para '{0}' ({1}) — aplicada em {2} instancia(s) ativa(s).", rule.ProcessName, rule.Summary, applied));
            TriggerCaptureAsync();
        }

        private void SaveSelectedProcessAsRule()
        {
            ProcessItem p = GetSelectedProcess();
            if (p == null) return;
            if (p.IsProtected)
            {
                SetStatus("Nao e permitido criar regra para processo critico do Windows (" + p.Name + ").");
                return;
            }

            bool hasActiveControls = p.EcoQoS || p.CpuCapPercent > 0 || p.LowIo;
            if (!hasActiveControls)
            {
                ProcessRule existing = _ruleEngine.GetRule(p.Name);
                if (existing != null)
                {
                    LoadRuleIntoForm(existing);
                }
                else
                {
                    ProcessRule draft = new ProcessRule();
                    draft.ProcessName = p.Name;
                    draft.EcoQoS = true;
                    LoadRuleIntoForm(draft);
                }
                NavigateTo("rules");
                SetStatus("Configure as opcoes da regra para '" + p.Name + "' e clique em 'Salvar Regra'.");
                return;
            }

            ProcessRule rule = new ProcessRule();
            rule.ProcessName = p.Name;
            rule.Enabled = true;
            rule.EcoQoS = p.EcoQoS;
            rule.CpuCapPercent = p.CpuCapPercent;
            rule.LowIoPriority = p.LowIo;

            string err;
            if (_ruleEngine.UpsertRule(rule, out err))
            {
                SaveCurrentConfig();
                RefreshRulesGrid();
                SetStatus(string.Format("Regra permanente salva para '{0}': {1} (config.json).", rule.ProcessName, rule.Summary));
                TriggerCaptureAsync();
            }
            else
            {
                SetStatus(err);
            }
        }

        private void RefreshRulesGrid()
        {
            if (_rulesGrid == null) return;
            _rulesGrid.ItemsSource = _ruleEngine.GetRulesSnapshot();
            if (_txtRulesStatus != null)
            {
                _txtRulesStatus.Text = string.Format(
                    "{0} regra(s) ativa(s) • {1} instancia(s) controlada(s)",
                    _ruleEngine.ActiveRuleCount,
                    _ruleEngine.EnforcedPidCount);
            }
        }

        private void ApplyConfigToUi()
        {
            _isLoadingConfig = true;
            try
            {
                _cbWorkingSets.IsChecked = _config.CleanWorkingSets;
                _cbFileCache.IsChecked = _config.CleanFileCache;
                _cbStandby.IsChecked = _config.CleanStandbyList;
                _cbLowStandby.IsChecked = _config.CleanLowStandbyList;
                _cbModified.IsChecked = _config.CleanModifiedPageList;
                _cbCombine.IsChecked = _config.CleanCombineMemory;
                _cbRegistry.IsChecked = _config.CleanRegistryCache;
                _cbAutoCleanRam.IsChecked = _config.AutoCleanRamEnabled;
                _sliderAutoRam.Value = _config.AutoCleanRamThreshold;
                _txtAutoRamLabel.Text = string.Format("{0:F0}%", _config.AutoCleanRamThreshold);

                _cpuReducer.ProBalanceThresholdPercent = _config.ProBalanceThreshold;
                _sliderProBalance.Value = _config.ProBalanceThreshold;
                _txtProBalanceLabel.Text = string.Format("Limite: {0:F0}%", _config.ProBalanceThreshold);
                _cpuReducer.ProBalanceEnabled = _config.ProBalanceEnabled;
                _cbProBalance.IsChecked = _config.ProBalanceEnabled;

                _cbHideSystem.IsChecked = _config.HideSystemProcesses;
                _cbAutoApplyRules.IsChecked = _config.AutoApplyRulesEnabled;
                if (_cbGlobalHotkeys != null) _cbGlobalHotkeys.IsChecked = _config.GlobalHotkeysEnabled;
                RefreshRulesGrid();
            }
            finally
            {
                _isLoadingConfig = false;
            }
        }

        private void SaveCurrentConfig()
        {
            if (_isLoadingConfig || _config == null) return;

            _config.CleanWorkingSets = _cbWorkingSets.IsChecked == true;
            _config.CleanFileCache = _cbFileCache.IsChecked == true;
            _config.CleanStandbyList = _cbStandby.IsChecked == true;
            _config.CleanLowStandbyList = _cbLowStandby.IsChecked == true;
            _config.CleanModifiedPageList = _cbModified.IsChecked == true;
            _config.CleanCombineMemory = _cbCombine.IsChecked == true;
            _config.CleanRegistryCache = _cbRegistry.IsChecked == true;
            _config.AutoCleanRamEnabled = _cbAutoCleanRam.IsChecked == true;
            _config.AutoCleanRamThreshold = _sliderAutoRam.Value;

            _config.ProBalanceEnabled = _cbProBalance.IsChecked == true;
            _config.ProBalanceThreshold = _sliderProBalance.Value;

            _config.HideSystemProcesses = _cbHideSystem.IsChecked == true;
            _config.AutoApplyRulesEnabled = _cbAutoApplyRules.IsChecked == true;
            if (_cbGlobalHotkeys != null) _config.GlobalHotkeysEnabled = _cbGlobalHotkeys.IsChecked == true;
            _config.ProcessRules = _ruleEngine.GetRulesSnapshot();

            _configService.Save(_config);
        }

        // =========================================================================
        // 5. DISCO, GPU & REDE
        // =========================================================================
        private UIElement BuildHardwareView()
        {
            ScrollViewer scroll = new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
            StackPanel root = new StackPanel();

            root.Children.Add(Theme.CreateHeading("Disco, GPU & Rede", 21));
            TextBlock sub = Theme.CreateSubtext("Monitoramento e ferramentas de otimizacao para os demais componentes do sistema.", 12.5);
            sub.Margin = new Thickness(0, 2, 0, 16);
            root.Children.Add(sub);

            // DISCO
            StackPanel diskSp = new StackPanel();
            DockPanel diskHead = new DockPanel();
            Button btnTemp = Theme.CreateAccentButton("Limpar Temporarios (%TEMP%)", Theme.AccentDisk, delegate { RunCleanTemp(); });
            DockPanel.SetDock(btnTemp, Dock.Right);
            diskHead.Children.Add(btnTemp);
            diskHead.Children.Add(Theme.CreateHeading("Disco / Armazenamento", 15.5));
            diskSp.Children.Add(diskHead);

            _txtDiskDetail = Theme.CreateSubtext("Carregando metricas de disco...", 12.5);
            _txtDiskDetail.Margin = new Thickness(0, 8, 0, 8);
            diskSp.Children.Add(_txtDiskDetail);

            _pbDriveC = new ProgressBar { Height = 10, Minimum = 0, Maximum = 100, Foreground = Theme.AccentDisk, Background = Theme.BgInput, BorderThickness = new Thickness(0) };
            diskSp.Children.Add(_pbDriveC);

            TextBlock diskNote = Theme.CreateSubtext("Dica: na aba 'Processos', voce pode definir I/O de Disco = VeryLow (NtSetInformationProcess) para processos pesados em segundo plano.", 11.5);
            diskNote.Margin = new Thickness(0, 10, 0, 0);
            diskSp.Children.Add(diskNote);

            Border diskCard = Theme.CreateCard(diskSp);
            diskCard.Margin = new Thickness(0, 0, 0, 14);
            root.Children.Add(diskCard);

            // GPU
            StackPanel gpuSp = new StackPanel();
            gpuSp.Children.Add(Theme.CreateHeading("Placa de Video (GPU)", 15.5));
            _txtGpuDetail = Theme.CreateSubtext("Detectando adaptador grafico...", 12.5);
            _txtGpuDetail.Margin = new Thickness(0, 8, 0, 10);
            gpuSp.Children.Add(_txtGpuDetail);

            TextBlock gpuStudy = Theme.CreateSubtext(
                "Nota de Estudo: O uso em tempo real da GPU vem dos contadores PDH 'GPU Engine' do Windows 10/11 e os dados do adaptador vem de WMI (Win32_VideoController). Para ir alem e controlar Power Limit, Clocks, Temperatura e Ventoinhas da GPU/CPU, o proximo passo de estudo e integrar NVML (NVIDIA), ADLX (AMD) e LibreHardwareMonitor.",
                11.8);
            gpuStudy.LineHeight = 18;
            gpuSp.Children.Add(gpuStudy);

            Border gpuCard = Theme.CreateCard(gpuSp);
            gpuCard.Margin = new Thickness(0, 0, 0, 14);
            root.Children.Add(gpuCard);

            // REDE
            StackPanel netSp = new StackPanel();
            DockPanel netHead = new DockPanel();
            Button btnDns = Theme.CreateAccentButton("Limpar Cache DNS", Theme.AccentNet, delegate { RunFlushDns(); });
            DockPanel.SetDock(btnDns, Dock.Right);
            netHead.Children.Add(btnDns);
            netHead.Children.Add(Theme.CreateHeading("Rede & Conectividade", 15.5));
            netSp.Children.Add(netHead);

            _txtNetDetail = Theme.CreateSubtext("Detectando interface de rede...", 12.5);
            _txtNetDetail.Margin = new Thickness(0, 8, 0, 0);
            netSp.Children.Add(_txtNetDetail);

            root.Children.Add(Theme.CreateCard(netSp));

            scroll.Content = root;
            return scroll;
        }

        // =========================================================================
        // 6. LOG DE APIS (MODO ESTUDO)
        // =========================================================================
        private UIElement BuildApiLogView()
        {
            DockPanel root = new DockPanel { LastChildFill = true };

            DockPanel top = new DockPanel { Margin = new Thickness(0, 0, 0, 12) };
            Button btnClear = Theme.CreateGhostButton("Limpar Log", delegate
            {
                ApiLogger.Clear();
                _logItems.Clear();
            });
            DockPanel.SetDock(btnClear, Dock.Right);
            top.Children.Add(btnClear);

            StackPanel titles = new StackPanel();
            titles.Children.Add(Theme.CreateHeading("Log de Chamadas Win32 / NT API (Modo Estudo)", 20));
            titles.Children.Add(Theme.CreateSubtext("Veja exatamente cada API do Windows que o aplicativo executa e o NTSTATUS / codigo retornado.", 12.5));
            top.Children.Add(titles);

            DockPanel.SetDock(top, Dock.Top);
            root.Children.Add(top);

            _logGrid = new DataGrid();
            Theme.ApplyDarkDataGridStyle(_logGrid);
            _logGrid.FontFamily = Theme.FontMono;
            _logGrid.FontSize = 11.8;
            _logGrid.ItemsSource = _logItems;
            _logGrid.Columns.Add(new DataGridTextColumn { Header = "Hora", Binding = new Binding("Timestamp"), Width = 92 });
            _logGrid.Columns.Add(new DataGridTextColumn { Header = "Modulo", Binding = new Binding("Component"), Width = 72 });
            _logGrid.Columns.Add(new DataGridTextColumn { Header = "Chamada de API", Binding = new Binding("ApiCall"), Width = new DataGridLength(1.2, DataGridLengthUnitType.Star) });
            _logGrid.Columns.Add(new DataGridTextColumn { Header = "Retorno / NTSTATUS", Binding = new Binding("Result"), Width = new DataGridLength(1, DataGridLengthUnitType.Star) });

            root.Children.Add(_logGrid);
            return root;
        }

        // =========================================================================
        // ACOES DE OTIMIZACAO
        // =========================================================================
        private MemoryCleanOptions ReadMemoryOptions()
        {
            MemoryCleanOptions opt = new MemoryCleanOptions();
            opt.WorkingSets = _cbWorkingSets.IsChecked == true;
            opt.SystemFileCache = _cbFileCache.IsChecked == true;
            opt.StandbyList = _cbStandby.IsChecked == true;
            opt.LowPriorityStandbyList = _cbLowStandby.IsChecked == true;
            opt.ModifiedPageList = _cbModified.IsChecked == true;
            opt.CombineMemory = _cbCombine.IsChecked == true;
            opt.RegistryCache = _cbRegistry.IsChecked == true;
            return opt;
        }

        private void RunRamClean()
        {
            RunRamClean(false);
        }

        private void RunRamClean(bool showTrayToast)
        {
            MemoryCleanOptions opt = ReadMemoryOptions();
            SetStatus("Limpando memoria RAM...");
            ThreadPool.QueueUserWorkItem(delegate
            {
                MemoryCleanResult res = _memoryReducer.CleanMemory(opt);
                Dispatcher.BeginInvoke(new Action(delegate
                {
                    _sessionFreedMb += res.FreedMb;
                    _txtRamSessionFreed.Text = string.Format("Total liberado nesta sessao: {0:F1} MB", _sessionFreedMb);
                    SetStatus(res.Summary);
                    if (showTrayToast || !IsVisible)
                    {
                        ShowTrayBalloon("SystemReduct — RAM Limpa", string.Format("{0:F1} MB liberados!", res.FreedMb));
                    }
                    TriggerCaptureAsync();
                }));
            });
        }

        private void SwitchSystemProfile(SystemProfile target, bool fromHotkey)
        {
            MemoryCleanOptions opt = ReadMemoryOptions();
            List<ProcessItem> procCopy = new List<ProcessItem>(_latestProcesses);
            SetStatus("Aplicando perfil " + ProfileManager.GetProfileLabel(target) + "...");

            ThreadPool.QueueUserWorkItem(delegate
            {
                ProfileSwitchResult res = _profileManager.ApplyProfile(
                    target, procCopy, _cpuReducer, _memoryReducer, _diskNetReducer, opt);

                Dispatcher.BeginInvoke(new Action(delegate
                {
                    if (res.RamFreedMb > 0)
                    {
                        _sessionFreedMb += res.RamFreedMb;
                        _txtRamSessionFreed.Text = string.Format("Total liberado nesta sessao: {0:F1} MB", _sessionFreedMb);
                    }

                    // Sincroniza UI do ProBalance sem disparar re-salvamento indevido
                    _isLoadingConfig = true;
                    try
                    {
                        _cbProBalance.IsChecked = _cpuReducer.ProBalanceEnabled;
                        _sliderProBalance.Value = _cpuReducer.ProBalanceThresholdPercent;
                        _txtProBalanceLabel.Text = string.Format("Limite: {0:F0}%", _cpuReducer.ProBalanceThresholdPercent);
                    }
                    finally
                    {
                        _isLoadingConfig = false;
                    }

                    UpdateProfileButtonsUi();
                    SetStatus(res.Summary);
                    if (fromHotkey || !IsVisible)
                    {
                        ShowTrayBalloon("SystemReduct — " + ProfileManager.GetProfileLabel(res.ActiveProfile), res.Summary);
                    }
                    TriggerCaptureAsync();
                }));
            });
        }

        private void UpdateProfileButtonsUi()
        {
            if (_btnProfileNormal == null) return;
            SystemProfile active = _profileManager.ActiveProfile;

            _btnProfileNormal.BorderBrush = active == SystemProfile.Normal ? Theme.AccentPrimary : Theme.BorderStrong;
            _btnProfileNormal.Background = active == SystemProfile.Normal ? Theme.BrushFromHex("#182B49") : Theme.BgCardHover;

            _btnProfileGame.BorderBrush = active == SystemProfile.Game ? Theme.AccentGpu : Theme.BorderStrong;
            _btnProfileGame.Background = active == SystemProfile.Game ? Theme.BrushFromHex("#113529") : Theme.BgCardHover;

            _btnProfileEco.BorderBrush = active == SystemProfile.Eco ? Theme.AccentDisk : Theme.BorderStrong;
            _btnProfileEco.Background = active == SystemProfile.Eco ? Theme.BrushFromHex("#3A2811") : Theme.BgCardHover;

            if (_txtProfileDesc != null)
            {
                if (active == SystemProfile.Game)
                    _txtProfileDesc.Text = "Perfil ativo: MODO JOGO (Alto Desempenho + ProBalance + apps em 2o plano contidos).";
                else if (active == SystemProfile.Eco)
                    _txtProfileDesc.Text = "Perfil ativo: MODO ECONOMIA (Economia de Energia + EcoQoS em segundo plano).";
                else
                    _txtProfileDesc.Text = "Perfil ativo: Padrao. Use Ctrl+Alt+M a qualquer momento para limpar RAM mesmo na bandeja.";
            }
        }

        private void ToggleStartupSetting(bool enable)
        {
            if (_updatingStartupCheckbox) return;
            SetStatus(enable ? "Configurando inicializacao com o Windows..." : "Removendo inicializacao com o Windows...");
            ThreadPool.QueueUserWorkItem(delegate
            {
                string msg;
                bool ok = StartupService.SetEnabled(enable, out msg);
                StartupStatus st = StartupService.GetStatus();
                Dispatcher.BeginInvoke(new Action(delegate
                {
                    _updatingStartupCheckbox = true;
                    try
                    {
                        _cbStartWithWindows.IsChecked = st.IsEnabled;
                        _cbStartWithWindows.ToolTip = "Status atual: " + st.ModeDescription;
                    }
                    finally
                    {
                        _updatingStartupCheckbox = false;
                    }
                    SetStatus(msg);
                }));
            });
        }

        // =========================================================================
        // ATALHOS GLOBAIS DE TECLADO (WIN32 RegisterHotKey)
        // =========================================================================
        private void OnWindowSourceInitialized(object sender, EventArgs e)
        {
            WindowInteropHelper helper = new WindowInteropHelper(this);
            _hwnd = helper.Handle;
            AttachHotkeyHook();
        }

        private void AttachHotkeyHook()
        {
            if (_hwnd == IntPtr.Zero) return;
            if (_hwndSource == null)
            {
                _hwndSource = HwndSource.FromHwnd(_hwnd);
                if (_hwndSource != null)
                {
                    _hwndSource.AddHook(WndProc);
                }
            }

            if (_config != null && _config.GlobalHotkeysEnabled)
            {
                RegisterGlobalHotkeys();
            }
        }

        private void RegisterGlobalHotkeys()
        {
            if (_hwnd == IntPtr.Zero || _hotkeysRegistered) return;
            uint mods = HotkeyApi.MOD_CONTROL | HotkeyApi.MOD_ALT | HotkeyApi.MOD_NOREPEAT;

            bool okM = HotkeyApi.RegisterHotKey(_hwnd, HotkeyApi.ID_CLEAN_RAM, mods, HotkeyApi.VK_M);
            bool okG = HotkeyApi.RegisterHotKey(_hwnd, HotkeyApi.ID_TOGGLE_GAME_MODE, mods, HotkeyApi.VK_G);
            bool okE = HotkeyApi.RegisterHotKey(_hwnd, HotkeyApi.ID_TOGGLE_ECO_MODE, mods, HotkeyApi.VK_E);
            _hotkeysRegistered = okM || okG || okE;

            ApiLogger.Log(
                "HOTKEY",
                "RegisterHotKey(Ctrl+Alt+M / G / E)",
                string.Format("M={0}, G={1}, E={2}", okM ? "OK" : "Em uso", okG ? "OK" : "Em uso", okE ? "OK" : "Em uso"),
                _hotkeysRegistered);
        }

        private void UnregisterGlobalHotkeys()
        {
            if (_hwnd == IntPtr.Zero || !_hotkeysRegistered) return;
            HotkeyApi.UnregisterHotKey(_hwnd, HotkeyApi.ID_CLEAN_RAM);
            HotkeyApi.UnregisterHotKey(_hwnd, HotkeyApi.ID_TOGGLE_GAME_MODE);
            HotkeyApi.UnregisterHotKey(_hwnd, HotkeyApi.ID_TOGGLE_ECO_MODE);
            _hotkeysRegistered = false;
            ApiLogger.Log("HOTKEY", "UnregisterHotKey(M / G / E)", "Atalhos globais desativados", true);
        }

        private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
        {
            if (msg == HotkeyApi.WM_HOTKEY)
            {
                int id = wParam.ToInt32();
                if (id == HotkeyApi.ID_CLEAN_RAM)
                {
                    ApiLogger.Log("HOTKEY", "WM_HOTKEY (Ctrl+Alt+M)", "Acionando limpeza rapida de RAM", true);
                    RunRamClean(true);
                    handled = true;
                }
                else if (id == HotkeyApi.ID_TOGGLE_GAME_MODE)
                {
                    SystemProfile next = _profileManager.ActiveProfile == SystemProfile.Game ? SystemProfile.Normal : SystemProfile.Game;
                    ApiLogger.Log("HOTKEY", "WM_HOTKEY (Ctrl+Alt+G)", "Alternando para " + ProfileManager.GetProfileLabel(next), true);
                    SwitchSystemProfile(next, true);
                    handled = true;
                }
                else if (id == HotkeyApi.ID_TOGGLE_ECO_MODE)
                {
                    SystemProfile next = _profileManager.ActiveProfile == SystemProfile.Eco ? SystemProfile.Normal : SystemProfile.Eco;
                    ApiLogger.Log("HOTKEY", "WM_HOTKEY (Ctrl+Alt+E)", "Alternando para " + ProfileManager.GetProfileLabel(next), true);
                    SwitchSystemProfile(next, true);
                    handled = true;
                }
            }
            return IntPtr.Zero;
        }

        private void RunCleanTemp()
        {
            SetStatus("Limpando arquivos temporarios...");
            ThreadPool.QueueUserWorkItem(delegate
            {
                TempCleanupResult res = _diskNetReducer.CleanTempFiles();
                Dispatcher.BeginInvoke(new Action(delegate
                {
                    SetStatus(string.Format("Disco: {0} arquivo(s) removidos ({1:F1} MB liberados, {2} em uso ignorados).", res.FilesDeleted, res.FreedMb, res.SkippedInUse));
                    TriggerCaptureAsync();
                }));
            });
        }

        private void RunFlushDns()
        {
            bool ok = _diskNetReducer.FlushDnsCache();
            SetStatus(ok ? "Rede: Cache DNS limpo com sucesso (DnsFlushResolverCache)." : "Rede: Falha ao limpar cache DNS.");
        }

        private void RunOptimizeAll()
        {
            MemoryCleanOptions opt = ReadMemoryOptions();
            List<ProcessItem> procCopy = new List<ProcessItem>(_latestProcesses);
            SetStatus("Executando otimizacao completa (RAM + CPU EcoQoS + DNS)...");

            ThreadPool.QueueUserWorkItem(delegate
            {
                MemoryCleanResult ramRes = _memoryReducer.CleanMemory(opt);
                int cpuCount = _cpuReducer.OptimizeBackgroundCpu(procCopy);
                bool dnsOk = _diskNetReducer.FlushDnsCache();

                Dispatcher.BeginInvoke(new Action(delegate
                {
                    _sessionFreedMb += ramRes.FreedMb;
                    _txtRamSessionFreed.Text = string.Format("Total liberado nesta sessao: {0:F1} MB", _sessionFreedMb);
                    SetStatus(string.Format(
                        "Otimizacao completa: {0:F1} MB de RAM liberados | {1} app(s) em EcoQoS | DNS {2}.",
                        ramRes.FreedMb, cpuCount, dnsOk ? "limpo" : "erro"));
                    TriggerCaptureAsync();
                }));
            });
        }

        // =========================================================================
        // LOOP DE MONITORAMENTO (1x/segundo em thread de fundo)
        // =========================================================================
        private void OnMonitorTick(object sender, EventArgs e)
        {
            TriggerCaptureAsync();
        }

        private void TriggerCaptureAsync()
        {
            if (_isCapturing) return;
            _isCapturing = true;
            _tickCounter++;
            bool captureProcs = (_tickCounter % 2 == 1); // Atualiza lista de processos a cada 2s (bem leve)

            ThreadPool.QueueUserWorkItem(delegate
            {
                try
                {
                    SystemSnapshot snap = _monitor.Capture();
                    List<ProcessItem> procs = null;
                    if (captureProcs)
                    {
                        procs = _processCatalog.Capture(_cpuReducer, _diskNetReducer, _ruleEngine);
                        _ruleEngine.Enforce(procs, _cpuReducer, _diskNetReducer, _memoryReducer, false);
                        _cpuReducer.TickProBalance(procs);
                    }

                    Dispatcher.BeginInvoke(new Action(delegate
                    {
                        ApplySnapshotToUi(snap, procs);
                    }));
                }
                finally
                {
                    _isCapturing = false;
                }
            });
        }

        private void ApplySnapshotToUi(SystemSnapshot snap, List<ProcessItem> procs)
        {
            // Overview Gauges & Sparklines
            _cpuGauge.SetValue(snap.CpuPercent, string.Format("{0:F0}%", snap.CpuPercent));
            _cpuSpark.UpdateData(snap.CpuHistory);
            string clockStr = snap.CpuCurrentMhz > 0
                ? string.Format(" • {0:F2} GHz", snap.CpuCurrentMhz / 1000.0)
                : "";
            _cpuCardSub.Text = string.Format("{0}\n{1} nucleos{2} • {3}",
                Truncate(snap.CpuName, 36), snap.LogicalCores, clockStr, snap.ActivePowerPlan);

            _ramGauge.SetValue(snap.RamPercent, string.Format("{0:F0}%", snap.RamPercent));
            _ramSpark.UpdateData(snap.RamHistory);
            _ramCardSub.Text = string.Format("{0:F1} / {1:F1} GB usados\nLivre: {2:F1} GB • Commit: {3:F1} GB",
                snap.RamUsedGb, snap.RamTotalGb, snap.RamFreeGb, snap.CommitUsedGb);

            _diskGauge.SetValue(snap.DiskActivePercent, string.Format("{0:F0}%", snap.DiskActivePercent));
            _diskSpark.UpdateData(snap.DiskHistory);
            _diskCardSub.Text = string.Format("Leitura: {0:F1} MB/s\nEscrita: {1:F1} MB/s",
                snap.DiskReadMbPerSec, snap.DiskWriteMbPerSec);

            _gpuGauge.SetValue(snap.GpuPercent, snap.GpuCounterAvailable ? string.Format("{0:F0}%", snap.GpuPercent) : "N/D");
            _gpuSpark.UpdateData(snap.GpuHistory);
            _gpuCardSub.Text = string.Format("{0}\nVRAM: {1}",
                Truncate(snap.GpuName, 26), snap.GpuVramTotalGb > 0.1 ? string.Format("{0:F1} GB", snap.GpuVramTotalGb) : "Compartilhada");

            _netGauge.SetValue(snap.NetTotalPercentScaled, FormatSpeedShort(snap.NetDownloadKbPerSec + snap.NetUploadKbPerSec));
            _netSpark.UpdateData(snap.NetHistory);
            _netCardSub.Text = string.Format("Down: {0}\nUp: {1}",
                FormatSpeed(snap.NetDownloadKbPerSec), FormatSpeed(snap.NetUploadKbPerSec));

            // RAM tab details + Kernel breakdown bar
            _txtRamLiveDetail.Text = string.Format("RAM Fisica: {0:F2} GB / {1:F2} GB ({2:F1}%) — Disponivel: {3:F2} GB",
                snap.RamUsedGb, snap.RamTotalGb, snap.RamPercent, snap.RamFreeGb);

            double totalMb = Math.Max(1.0, snap.RamActiveMb + snap.RamModifiedMb + snap.RamStandbyMb + snap.RamFreeRealMb);
            _colRamActive.Width = new GridLength(Math.Max(0.5, (snap.RamActiveMb / totalMb) * 100.0), GridUnitType.Star);
            _colRamModified.Width = new GridLength(Math.Max(snap.RamModifiedMb > 1 ? 0.8 : 0.0, (snap.RamModifiedMb / totalMb) * 100.0), GridUnitType.Star);
            _colRamStandby.Width = new GridLength(Math.Max(snap.RamStandbyMb > 1 ? 0.8 : 0.0, (snap.RamStandbyMb / totalMb) * 100.0), GridUnitType.Star);
            _colRamFree.Width = new GridLength(Math.Max(0.5, (snap.RamFreeRealMb / totalMb) * 100.0), GridUnitType.Star);

            string kernelNote = snap.HasKernelMemoryLists
                ? "listas reais do kernel"
                : "estimativa — execute como Admin para Standby/Modified exatos";
            _txtRamBreakdown.Text = string.Format(
                "Em Uso: {0}  |  Modificada: {1}  |  Standby: {2}  |  Livre: {3}  ({4})",
                FormatMbOrGb(snap.RamActiveMb),
                FormatMbOrGb(snap.RamModifiedMb),
                FormatMbOrGb(snap.RamStandbyMb),
                FormatMbOrGb(snap.RamFreeRealMb),
                kernelNote);

            _txtRamKernelStats.Text = string.Format(
                "System Cache: {0}  |  Kernel Pool: {1}  |  Processos: {2}  |  Threads: {3:N0}  |  Handles: {4:N0}",
                FormatMbOrGb(snap.SystemCacheMb),
                FormatMbOrGb(snap.KernelPoolMb),
                snap.ProcessCount,
                snap.ThreadCount,
                snap.HandleCount);

            // Auto-clean RAM check
            if (_cbAutoCleanRam.IsChecked == true &&
                snap.RamPercent >= _sliderAutoRam.Value &&
                (DateTime.UtcNow - _lastAutoRamClean).TotalSeconds >= 60)
            {
                _lastAutoRamClean = DateTime.UtcNow;
                RunRamClean();
            }

            // CPU tab details + Per-Core Bars & Frequency
            if (_txtCpuFreqStats != null)
            {
                if (snap.CpuCurrentMhz > 0 && snap.CpuMaxMhz > 0)
                {
                    _txtCpuFreqStats.Text = string.Format(
                        "Clock: {0:F2} / {1:F2} GHz ({2} MHz)  •  Threads: {3:N0}  •  Handles: {4:N0}",
                        snap.CpuCurrentMhz / 1000.0, snap.CpuMaxMhz / 1000.0, snap.CpuCurrentMhz,
                        snap.ThreadCount, snap.HandleCount);
                }
                else
                {
                    _txtCpuFreqStats.Text = string.Format("Threads: {0:N0}  •  Handles: {1:N0}", snap.ThreadCount, snap.HandleCount);
                }
            }
            if (snap.CoreCpuPercents != null)
            {
                int n = Math.Min(snap.CoreCpuPercents.Length, _coreBars.Count);
                for (int i = 0; i < n; i++)
                {
                    double pct = snap.CoreCpuPercents[i];
                    _coreBars[i].Value = pct;
                    _coreBars[i].Foreground = pct >= 85 ? Theme.AccentDanger : (pct >= 60 ? Theme.AccentDisk : Theme.AccentCpu);
                    _coreLabels[i].Text = string.Format("Core {0}: {1:F0}%", i, pct);
                }
            }

            _txtProBalanceStatus.Text = string.Format("Processos atualmente contidos pelo ProBalance: {0}", _cpuReducer.ProBalanceActiveCount);
            _txtCpuPowerActive.Text = "Plano ativo no Windows: " + snap.ActivePowerPlan;
            HighlightPowerButton(_btnPowerSaver, snap.ActivePowerPlanGuid == PowerApi.PowerSaverGuid);
            HighlightPowerButton(_btnPowerBalanced, snap.ActivePowerPlanGuid == PowerApi.BalancedGuid);
            HighlightPowerButton(_btnPowerHigh, snap.ActivePowerPlanGuid == PowerApi.HighPerformanceGuid);

            // Hardware tab details
            double driveUsedPct = snap.SystemDriveTotalGb > 0
                ? ((snap.SystemDriveTotalGb - snap.SystemDriveFreeGb) / snap.SystemDriveTotalGb) * 100.0
                : 0;
            _pbDriveC.Value = driveUsedPct;
            _txtDiskDetail.Text = string.Format(
                "Unidade {0}: {1:F1} GB livres de {2:F1} GB ({3:F0}% ocupado)  |  Atividade: {4:F0}%  |  Leitura: {5:F1} MB/s  |  Escrita: {6:F1} MB/s",
                snap.SystemDriveName ?? "C:\\", snap.SystemDriveFreeGb, snap.SystemDriveTotalGb, driveUsedPct,
                snap.DiskActivePercent, snap.DiskReadMbPerSec, snap.DiskWriteMbPerSec);

            _txtGpuDetail.Text = string.Format(
                "Adaptador: {0}\nVRAM Detectada: {1}  |  Uso 3D/Engine: {2}",
                snap.GpuName,
                snap.GpuVramTotalGb > 0.1 ? string.Format("{0:F2} GB", snap.GpuVramTotalGb) : "Integrada / Nao informada via WMI",
                snap.GpuCounterAvailable ? string.Format("{0:F1}%", snap.GpuPercent) : "Contador PDH indisponivel");

            _txtNetDetail.Text = string.Format(
                "Interface Principal: {0}\nDownload: {1}  |  Upload: {2}",
                snap.ActiveNicName, FormatSpeed(snap.NetDownloadKbPerSec), FormatSpeed(snap.NetUploadKbPerSec));

            // Processes table
            if (procs != null)
            {
                _latestProcesses = procs;
                RefreshProcessGrid();
                if (_txtRulesStatus != null)
                {
                    _txtRulesStatus.Text = string.Format(
                        "{0} regra(s) ativa(s) • {1} instancia(s) controlada(s)",
                        _ruleEngine.ActiveRuleCount,
                        _ruleEngine.EnforcedPidCount);
                }
            }

            // Tray icon badge (estilo Mem Reduct: mostra % de RAM no icone!)
            UpdateTrayIcon(snap.RamPercent, snap.CpuPercent);
        }

        private void HighlightPowerButton(Button btn, bool active)
        {
            btn.BorderBrush = active ? Theme.AccentCpu : Theme.BorderStrong;
            btn.Background = active ? Theme.BrushFromHex("#152E47") : Theme.BgCardHover;
        }

        private void RefreshProcessGrid()
        {
            int selectedPid = -1;
            ProcessItem current = _procGrid.SelectedItem as ProcessItem;
            if (current != null) selectedPid = current.Pid;

            string query = (_txtProcFilter.Text ?? "").Trim();
            bool hideSys = _cbHideSystem.IsChecked == true;

            List<ProcessItem> filtered = new List<ProcessItem>();
            foreach (ProcessItem item in _latestProcesses)
            {
                if (hideSys && item.IsProtected) continue;
                if (!string.IsNullOrEmpty(query))
                {
                    bool matchName = item.Name.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0;
                    bool matchPid = item.Pid.ToString().IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0;
                    if (!matchName && !matchPid) continue;
                }
                filtered.Add(item);
            }

            int sortMode = _cmbProcSort != null ? _cmbProcSort.SelectedIndex : 0;
            filtered.Sort(delegate(ProcessItem a, ProcessItem b)
            {
                if (sortMode == 1)
                {
                    int c = b.RamMb.CompareTo(a.RamMb);
                    return c != 0 ? c : b.CpuPercent.CompareTo(a.CpuPercent);
                }
                if (sortMode == 2)
                {
                    int c = b.DiskIoKbPerSec.CompareTo(a.DiskIoKbPerSec);
                    return c != 0 ? c : b.CpuPercent.CompareTo(a.CpuPercent);
                }
                int cmp = b.CpuPercent.CompareTo(a.CpuPercent);
                return cmp != 0 ? cmp : b.RamMb.CompareTo(a.RamMb);
            });

            _procGrid.ItemsSource = filtered;
            _txtProcCount.Text = filtered.Count + " processo(s)";

            if (selectedPid > 0)
            {
                for (int i = 0; i < filtered.Count; i++)
                {
                    if (filtered[i].Pid == selectedPid)
                    {
                        _procGrid.SelectedIndex = i;
                        break;
                    }
                }
            }
        }

        private void HandleApiLogAdded(ApiLogEntry entry)
        {
            Dispatcher.BeginInvoke(new Action(delegate
            {
                _logItems.Insert(0, entry);
                while (_logItems.Count > 250)
                {
                    _logItems.RemoveAt(_logItems.Count - 1);
                }
            }));
        }

        private void SetStatus(string text)
        {
            _statusBanner.Text = string.Format("[{0}] {1}", DateTime.Now.ToString("HH:mm:ss"), text);
        }

        // =========================================================================
        // BANDEJA DO SISTEMA (SYSTEM TRAY - ESTILO MEM REDUCT)
        // =========================================================================
        private void InitTrayIcon()
        {
            _trayIcon = new Forms.NotifyIcon();
            _trayIcon.Visible = true;
            _trayIcon.Text = "SystemReduct";
            _trayIcon.DoubleClick += delegate
            {
                Dispatcher.BeginInvoke(new Action(RestoreFromTray));
            };

            Forms.ContextMenuStrip menu = new Forms.ContextMenuStrip();
            menu.Items.Add("Abrir SystemReduct", null, delegate { Dispatcher.BeginInvoke(new Action(RestoreFromTray)); });
            menu.Items.Add("Limpar RAM Agora (Ctrl+Alt+M)", null, delegate { Dispatcher.BeginInvoke(new Action(delegate { RunRamClean(true); })); });
            menu.Items.Add("Otimizar Tudo", null, delegate { Dispatcher.BeginInvoke(new Action(RunOptimizeAll)); });
            menu.Items.Add(new Forms.ToolStripSeparator());
            menu.Items.Add("Perfil: Modo Jogo (Ctrl+Alt+G)", null, delegate { Dispatcher.BeginInvoke(new Action(delegate { SwitchSystemProfile(SystemProfile.Game, true); })); });
            menu.Items.Add("Perfil: Modo Economia (Ctrl+Alt+E)", null, delegate { Dispatcher.BeginInvoke(new Action(delegate { SwitchSystemProfile(SystemProfile.Eco, true); })); });
            menu.Items.Add("Perfil: Padrao", null, delegate { Dispatcher.BeginInvoke(new Action(delegate { SwitchSystemProfile(SystemProfile.Normal, true); })); });
            menu.Items.Add(new Forms.ToolStripSeparator());
            menu.Items.Add("Sair", null, delegate
            {
                Dispatcher.BeginInvoke(new Action(delegate
                {
                    Close();
                }));
            });
            _trayIcon.ContextMenuStrip = menu;
            UpdateTrayIcon(0, 0);
        }

        private void RestoreFromTray()
        {
            Show();
            WindowState = WindowState.Normal;
            Activate();
        }

        private void ShowTrayBalloon(string title, string text)
        {
            if (_trayIcon != null)
            {
                _trayIcon.ShowBalloonTip(2500, title, text, Forms.ToolTipIcon.Info);
            }
        }

        private void UpdateTrayIcon(double ramPct, double cpuPct)
        {
            if (_trayIcon == null) return;
            _trayIcon.Text = string.Format("SystemReduct — RAM: {0:F0}% | CPU: {1:F0}%", ramPct, cpuPct);

            try
            {
                using (Bitmap bmp = new Bitmap(16, 16))
                using (Graphics g = Graphics.FromImage(bmp))
                {
                    System.Drawing.Color bgColor = ramPct >= 85
                        ? System.Drawing.Color.FromArgb(220, 38, 38)
                        : ramPct >= 70
                            ? System.Drawing.Color.FromArgb(217, 119, 6)
                            : System.Drawing.Color.FromArgb(37, 99, 235);

                    g.Clear(bgColor);
                    using (Font f = new Font("Segoe UI", 7.2f, System.Drawing.FontStyle.Bold))
                    using (System.Drawing.Brush textBrush = new SolidBrush(System.Drawing.Color.White))
                    {
                        string label = string.Format("{0:F0}", Math.Min(99, ramPct));
                        SizeF sz = g.MeasureString(label, f);
                        g.DrawString(label, f, textBrush, (16 - sz.Width) / 2f, (16 - sz.Height) / 2f);
                    }

                    IntPtr hIcon = bmp.GetHicon();
                    Icon newIcon = System.Drawing.Icon.FromHandle(hIcon);
                    _trayIcon.Icon = newIcon;

                    if (_currentTrayIconHandle != null)
                    {
                        DestroyIcon(_currentTrayIconHandle.Handle);
                        _currentTrayIconHandle.Dispose();
                    }
                    _currentTrayIconHandle = newIcon;
                }
            }
            catch
            {
            }
        }

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        private static extern bool DestroyIcon(IntPtr handle);

        private void RestartAsAdministrator()
        {
            try
            {
                string exePath = Process.GetCurrentProcess().MainModule.FileName;
                ProcessStartInfo psi = new ProcessStartInfo(exePath);
                psi.Verb = "runas";
                psi.UseShellExecute = true;
                Process.Start(psi);
                Close();
            }
            catch (Exception ex)
            {
                SetStatus("Elevacao cancelada: " + ex.Message);
            }
        }

        private void OnWindowClosing(object sender, System.ComponentModel.CancelEventArgs e)
        {
            _uiTimer.Stop();
            UnregisterGlobalHotkeys();
            if (_hwndSource != null)
            {
                _hwndSource.RemoveHook(WndProc);
            }

            // Reverte perfil temporario (Modo Jogo/Economia) antes de salvar config padrao
            _profileManager.RevertOnExit(_cpuReducer, _diskNetReducer);
            SaveCurrentConfig();
            ApiLogger.OnEntryAdded -= HandleApiLogAdded;

            // Sempre libera Job Objects e prioridades do ProBalance ao sair!
            _cpuReducer.Dispose();
            _monitor.Dispose();

            if (_trayIcon != null)
            {
                _trayIcon.Visible = false;
                _trayIcon.Dispose();
            }
            if (_currentTrayIconHandle != null)
            {
                DestroyIcon(_currentTrayIconHandle.Handle);
                _currentTrayIconHandle.Dispose();
            }
        }

        private static string Truncate(string s, int max)
        {
            if (string.IsNullOrEmpty(s)) return "";
            if (s.Length <= max) return s;
            return s.Substring(0, max - 3) + "...";
        }

        private static string FormatSpeed(double kbPerSec)
        {
            if (kbPerSec >= 1024.0) return string.Format("{0:F2} MB/s", kbPerSec / 1024.0);
            return string.Format("{0:F0} KB/s", kbPerSec);
        }

        private static string FormatSpeedShort(double kbPerSec)
        {
            if (kbPerSec >= 1024.0) return string.Format("{0:F1}M", kbPerSec / 1024.0);
            return string.Format("{0:F0}K", kbPerSec);
        }

        private static string FormatMbOrGb(double mb)
        {
            if (mb >= 1024.0) return string.Format("{0:F2} GB", mb / 1024.0);
            return string.Format("{0:F0} MB", mb);
        }
    }
}
