using System.Text.Json;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;
using Microsoft.Win32;
using PowerManager.Platform.Storage;

namespace PowerManager.UI;

internal sealed class MainForm : Form
{
    private readonly AppPaths _paths;
    private readonly UiBackendService _backend;
    private readonly bool _debug;
    private readonly bool _smokeTest;
    private readonly string? _smokeAuditScriptPath;
    private readonly bool _initialExpanded;
    private readonly WebView2 _webView;
    private readonly WindowWidthAnimator _widthAnimator;
    private readonly WebRpcBridge _rpcBridge;
    private readonly System.Windows.Forms.Timer _powerRefreshTimer;
    private readonly System.Windows.Forms.Timer _stateRefreshTimer;
    private FileSystemWatcher? _stateWatcher;
    private bool _lastMaximized;

    public bool SmokeTestPassed { get; private set; }
    public string? SmokeTestFailure { get; private set; }
    private bool _smokeAuditStarted;

    public MainForm(AppPaths paths, UiBackendService backend, bool debug, bool smokeTest, string? smokeAuditScriptPath = null)
    {
        _paths = paths;
        _backend = backend;
        _debug = debug;
        _smokeTest = smokeTest;
        _smokeAuditScriptPath = smokeAuditScriptPath;
        _initialExpanded = backend.GetRulesExpandedPref();

        bool dark = EmbeddedWebAssets.IsSystemDarkMode();
        Color bg = EmbeddedWebAssets.GetThemeBackground(dark);

        Text = "PowerManager";
        BackColor = bg;
        StartPosition = FormStartPosition.CenterScreen;
        AutoScaleMode = AutoScaleMode.Dpi;
        Icon = EmbeddedWebAssets.LoadEmbeddedIcon();

        _widthAnimator = new WindowWidthAnimator(this);
        _widthAnimator.ApplyInitialBounds(expanded: _initialExpanded);

        _rpcBridge = new WebRpcBridge(
            backend,
            onSetExpanded: expanded => BeginInvoke(() => _widthAnimator.AnimateTo(expanded)),
            onCloseWindow: () => BeginInvoke(Close),
            onSmokeReady: () =>
            {
                if (_smokeTest)
                {
                    if (!string.IsNullOrWhiteSpace(_smokeAuditScriptPath))
                    {
                        BeginInvoke(RunSmokeLayoutAuditAsync);
                    }
                    else
                    {
                        SmokeTestPassed = true;
                        BeginInvoke(Close);
                    }
                }
                else
                {
                    SmokeTestPassed = true;
                }
            });

        _webView = new WebView2
        {
            Dock = DockStyle.Fill,
            DefaultBackgroundColor = bg,
            AllowExternalDrop = false
        };
        Controls.Add(_webView);

        _powerRefreshTimer = new System.Windows.Forms.Timer { Interval = 250 };
        _powerRefreshTimer.Tick += (_, _) =>
        {
            _powerRefreshTimer.Stop();
            PostPowerChanged();
        };

        _stateRefreshTimer = new System.Windows.Forms.Timer { Interval = 150 };
        _stateRefreshTimer.Tick += (_, _) =>
        {
            _stateRefreshTimer.Stop();
            PostPowerChanged();
        };

        InitStateWatcher();

        Shown += OnFormShownAsync;
        Activated += OnFormActivated;
        SizeChanged += OnFormSizeChanged;
        SystemEvents.UserPreferenceChanged += OnUserPreferenceChanged;
        SystemEvents.PowerModeChanged += OnPowerModeChanged;
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        EmbeddedWebAssets.ApplyTitleBarTheme(Handle, EmbeddedWebAssets.IsSystemDarkMode());
        _widthAnimator.ApplyInitialBounds(expanded: _initialExpanded);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            SystemEvents.UserPreferenceChanged -= OnUserPreferenceChanged;
            SystemEvents.PowerModeChanged -= OnPowerModeChanged;
            _stateWatcher?.Dispose();
            _powerRefreshTimer.Dispose();
            _stateRefreshTimer.Dispose();
            _widthAnimator.Dispose();
        }

        base.Dispose(disposing);
    }

    private void InitStateWatcher()
    {
        try
        {
            _paths.EnsureDirectoriesExist();
            var watcher = new FileSystemWatcher(_paths.BatteryChargeDir, "state.json")
            {
                NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName | NotifyFilters.CreationTime
            };
            watcher.Changed += OnStateFileChanged;
            watcher.Created += OnStateFileChanged;
            watcher.Renamed += OnStateFileChanged;
            watcher.EnableRaisingEvents = true;
            _stateWatcher = watcher;
        }
        catch
        {
            // 监听创建失败不阻断界面运行，仍可通过焦点切换/F5/手动刷新获取状态
        }
    }

    private void OnStateFileChanged(object sender, FileSystemEventArgs e)
    {
        if (IsDisposed || !IsHandleCreated)
        {
            return;
        }

        try
        {
            BeginInvoke(() =>
            {
                if (IsDisposed)
                {
                    return;
                }

                // state.json 由 Battery-ChargeLimit 原子替换后立即防抖刷新 UI（取代盲猜延迟）
                _stateRefreshTimer.Stop();
                _stateRefreshTimer.Start();
            });
        }
        catch (ObjectDisposedException)
        {
            // 关窗竞态忽略
        }
        catch (InvalidOperationException)
        {
            // 句柄销毁竞态忽略
        }
    }

    private void OnPowerModeChanged(object sender, PowerModeChangedEventArgs e)
    {
        if (e.Mode is not (PowerModes.StatusChange or PowerModes.Resume) || IsDisposed || !IsHandleCreated)
        {
            return;
        }

        BeginInvoke(() =>
        {
            if (IsDisposed)
            {
                return;
            }

            // 纯事件驱动防抖：250ms 后立刻刷新电源模式与实时 BatteryStatus；EC 读数由 _stateWatcher 在 state.json 落盘时精确推送
            _powerRefreshTimer.Stop();
            _powerRefreshTimer.Start();
        });
    }

    private void PostPowerChanged()
    {
        if (_webView.CoreWebView2 is not null && !IsDisposed)
        {
            _webView.CoreWebView2.PostWebMessageAsJson("{\"event\":\"power_changed\"}");
        }
    }

    private void OnUserPreferenceChanged(object sender, UserPreferenceChangedEventArgs e)
    {
        if (e.Category != UserPreferenceCategory.General || IsDisposed || !IsHandleCreated)
        {
            return;
        }

        BeginInvoke(() =>
        {
            if (IsDisposed)
            {
                return;
            }

            bool dark = EmbeddedWebAssets.IsSystemDarkMode();
            Color bg = EmbeddedWebAssets.GetThemeBackground(dark);
            BackColor = bg;
            _webView.DefaultBackgroundColor = bg;
            EmbeddedWebAssets.ApplyTitleBarTheme(Handle, dark);
        });
    }

    private async void OnFormShownAsync(object? sender, EventArgs e)
    {
        try
        {
            string userDataFolder = Path.Combine(_paths.UiDir, "webview2");
            Directory.CreateDirectory(userDataFolder);

            var env = await CoreWebView2Environment.CreateAsync(
                browserExecutableFolder: null,
                userDataFolder: userDataFolder);

            await _webView.EnsureCoreWebView2Async(env);

            var settings = _webView.CoreWebView2.Settings;
            settings.AreDefaultContextMenusEnabled = _debug;
            settings.AreDevToolsEnabled = _debug;
            settings.AreBrowserAcceleratorKeysEnabled = _debug;
            settings.IsStatusBarEnabled = false;
            settings.IsZoomControlEnabled = false;

            _webView.CoreWebView2.WebMessageReceived += OnWebMessageReceived;
            _webView.CoreWebView2.NavigationCompleted += (_, _) => PostWindowState();
            _webView.CoreWebView2.NavigateToString(EmbeddedWebAssets.BuildInlineHtml());

            if (!_smokeTest)
            {
                _ = _backend.TriggerBackgroundEcRefreshOnOpenAsync();
            }

            if (_smokeTest)
            {
                _ = Task.Run(async () =>
                {
                    await Task.Delay(8000);
                    if (!IsDisposed && IsHandleCreated)
                    {
                        BeginInvoke(Close);
                    }
                });
            }
        }
        catch (Exception ex)
        {
            if (!_smokeTest)
            {
                MessageBox.Show(
                    $"无法初始化 WebView2 运行时：{ex.Message}\n请确认系统已安装 Microsoft Edge WebView2 Runtime。",
                    "PowerManager",
                    MessageBoxButtons.OK,
                    MessageBoxIcon.Error);
            }

            Close();
        }
    }

    private void OnFormActivated(object? sender, EventArgs e)
    {
        if (_webView.CoreWebView2 is not null)
        {
            _webView.CoreWebView2.PostWebMessageAsJson("{\"event\":\"focus\"}");
        }
    }

    private void OnFormSizeChanged(object? sender, EventArgs e)
    {
        bool maximized = WindowState == FormWindowState.Maximized;
        if (maximized != _lastMaximized)
        {
            _lastMaximized = maximized;
            PostWindowState();
        }
    }

    private void PostWindowState()
    {
        if (_webView.CoreWebView2 is not null && !IsDisposed)
        {
            bool maximized = WindowState == FormWindowState.Maximized;
            _lastMaximized = maximized;
            _webView.CoreWebView2.PostWebMessageAsJson(
                maximized
                    ? "{\"event\":\"window_state\",\"maximized\":true}"
                    : "{\"event\":\"window_state\",\"maximized\":false}");
        }
    }

    private async void RunSmokeLayoutAuditAsync()
    {
        if (_smokeAuditStarted || IsDisposed || _webView.CoreWebView2 is null)
        {
            return;
        }

        _smokeAuditStarted = true;
        try
        {
            if (string.IsNullOrWhiteSpace(_smokeAuditScriptPath) || !File.Exists(_smokeAuditScriptPath))
            {
                SmokeTestPassed = false;
                SmokeTestFailure = $"Smoke audit script not found: {_smokeAuditScriptPath}";
                Console.Error.WriteLine(SmokeTestFailure);
                return;
            }

            string auditLib = await File.ReadAllTextAsync(_smokeAuditScriptPath);
            _ = await _webView.CoreWebView2.ExecuteScriptAsync(auditLib);

            const string script = """
                (() => {
                  if (typeof window.__pmAuditLayout !== 'function') {
                    return { ok: false, stage: 'bootstrap', violations: ['MISSING___pmAuditLayout'] };
                  }
                  const stages = [];
                  stages.push({ stage: 'initial', report: window.__pmAuditLayout() });

                  const runTile = document.getElementById('t-run');
                  if (runTile && !runTile.classList.contains('on') && !runTile.classList.contains('draft')) {
                    runTile.click();
                  }
                  stages.push({ stage: 'draft', report: window.__pmAuditLayout() });

                  const forcedBar = document.getElementById('forced-sleep-bar');
                  if (forcedBar) forcedBar.classList.remove('hidden');
                  stages.push({ stage: 'draft_forced', report: window.__pmAuditLayout() });

                  const failed = stages.filter(s => !s.report.ok);
                  return {
                    ok: failed.length === 0,
                    stages
                  };
                })()
                """;

            string raw = await _webView.CoreWebView2.ExecuteScriptAsync(script);
            _paths.EnsureDirectoriesExist();
            string auditPath = Path.Combine(_paths.UiDir, "smoke-audit.json");
            File.WriteAllText(auditPath, raw);

            using var doc = JsonDocument.Parse(raw);
            bool ok = doc.RootElement.ValueKind == JsonValueKind.Object
                && doc.RootElement.TryGetProperty("ok", out var okProp)
                && okProp.ValueKind == JsonValueKind.True;

            SmokeTestPassed = ok;
            if (!ok)
            {
                SmokeTestFailure = raw;
                Console.Error.WriteLine($"WebView2 smoke layout audit failed: {raw}");
            }
        }
        catch (Exception ex)
        {
            SmokeTestPassed = false;
            SmokeTestFailure = ex.ToString();
            Console.Error.WriteLine($"WebView2 smoke layout audit exception: {ex}");
        }
        finally
        {
            if (!IsDisposed)
            {
                Close();
            }
        }
    }

    private async void OnWebMessageReceived(object? sender, CoreWebView2WebMessageReceivedEventArgs e)
    {
        string? responseJson = await _rpcBridge.HandleMessageAsync(e.WebMessageAsJson);
        if (responseJson is not null && _webView.CoreWebView2 is not null && !IsDisposed)
        {
            _webView.CoreWebView2.PostWebMessageAsJson(responseJson);
        }
    }
}
