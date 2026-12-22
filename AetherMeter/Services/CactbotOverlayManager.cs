using System;
using System.Drawing;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;
using Dalamud.Plugin.Services;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

namespace AetherMeter.Services;

public sealed class CactbotOverlayManager : IDisposable
{
    private const int GwlExStyle = -20;
    private const int WsExTransparent = 0x00000020;
    private const int WsExLayered = 0x00080000;
    private const int WsExNoActivate = 0x08000000;
    private const int WsExToolWindow = 0x00000080;

    [DllImport("user32.dll", SetLastError = true)]
    private static extern int GetWindowLong(nint hWnd, int nIndex);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern int SetWindowLong(nint hWnd, int nIndex, int dwNewLong);

    private readonly Configuration config;
    private readonly IPluginLog log;
    private readonly string webViewDataDir;
    private readonly object sync = new();

    private Thread? uiThread;
    private ApplicationContext? appContext;
    private Control? marshaler;
    private ManualResetEventSlim? threadReady;
    private OverlayForm? overlayForm;
    private ConfigHostForm? configForm;
    private bool disposed;

    public bool IsOverlayRunning => this.overlayForm is { IsDisposed: false, Visible: true };
    public bool IsConfigOpen => this.configForm is { IsDisposed: false, Visible: true };
    public string? LastError { get; private set; }

    public CactbotOverlayManager(Configuration config, IPluginLog log, string pluginConfigDirectory)
    {
        this.config = config;
        this.log = log;
        this.webViewDataDir = Path.Combine(pluginConfigDirectory, "WebView2Data");
    }

    public void SetOverlayEnabled(bool enabled)
    {
        if (this.disposed)
        {
            return;
        }

        if (!enabled)
        {
            InvokeOnUiThread(() =>
            {
                if (this.overlayForm is { IsDisposed: false })
                {
                    this.overlayForm.Hide();
                }
            });
            return;
        }

        EnsureUiThread();
        InvokeOnUiThread(() =>
        {
            try
            {
                this.LastError = null;
                if (this.overlayForm == null || this.overlayForm.IsDisposed)
                {
                    this.overlayForm = new OverlayForm(this.config, this.webViewDataDir, this.log, err => this.LastError = err);
                }

                this.overlayForm.ApplyBoundsFromConfig();
                this.overlayForm.SetLocked(this.config.CactbotLocked);
                this.overlayForm.Navigate(BuildOverlayUrl(this.config.CactbotOverlayUrl, this.config.WebSocketUrl));
                this.overlayForm.Show();
            }
            catch (Exception ex)
            {
                this.LastError = ex.Message;
                this.log.Error(ex, "Failed to open Cactbot overlay window");
            }
        });
    }

    public void SetOverlayLocked(bool locked)
    {
        InvokeOnUiThread(() =>
        {
            if (this.overlayForm is { IsDisposed: false })
            {
                this.overlayForm.SetLocked(locked);
            }
        });
    }

    public void ReloadOverlay()
    {
        if (!this.config.CactbotEnabled)
        {
            return;
        }

        EnsureUiThread();
        InvokeOnUiThread(() =>
        {
            if (this.overlayForm is { IsDisposed: false })
            {
                this.overlayForm.Navigate(BuildOverlayUrl(this.config.CactbotOverlayUrl, this.config.WebSocketUrl), forceReload: true);
            }
        });
    }

    public void OpenCactbotConfig()
    {
        if (this.disposed)
        {
            return;
        }

        EnsureUiThread();
        InvokeOnUiThread(() =>
        {
            try
            {
                this.LastError = null;
                if (this.configForm == null || this.configForm.IsDisposed)
                {
                    this.configForm = new ConfigHostForm(this.webViewDataDir, this.log, err => this.LastError = err);
                }

                this.configForm.Navigate(BuildOverlayUrl(this.config.CactbotConfigUrl, this.config.WebSocketUrl));
                if (!this.configForm.Visible)
                {
                    this.configForm.Show();
                }

                this.configForm.BringToFront();
                this.configForm.Activate();
            }
            catch (Exception ex)
            {
                this.LastError = ex.Message;
                this.log.Error(ex, "Failed to open Cactbot Config window");
            }
        });
    }

    public static string BuildOverlayUrl(string baseUrl, string wsUrl)
    {
        var trimmedBase = string.IsNullOrWhiteSpace(baseUrl)
            ? "https://overlayplugin.github.io/cactbot/ui/raidboss/raidboss.html"
            : baseUrl.Trim();

        if (trimmedBase.Contains("OVERLAY_WS=", StringComparison.OrdinalIgnoreCase))
        {
            return trimmedBase;
        }

        var ws = string.IsNullOrWhiteSpace(wsUrl) ? "ws://127.0.0.1:10501/ws" : wsUrl.Trim();
        var sep = trimmedBase.Contains('?', StringComparison.Ordinal) ? "&" : "?";
        return $"{trimmedBase}{sep}OVERLAY_WS={Uri.EscapeDataString(ws)}";
    }

    private void EnsureUiThread()
    {
        lock (this.sync)
        {
            if (this.uiThread is { IsAlive: true })
            {
                return;
            }

            this.threadReady = new ManualResetEventSlim(false);
            this.uiThread = new Thread(() =>
            {
                try
                {
                    Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
                }
                catch
                {
                    // Ignore if DPI mode is already set for this process.
                }

                this.marshaler = new Control();
                _ = this.marshaler.Handle;
                this.appContext = new ApplicationContext();
                this.threadReady.Set();

                Application.Run(this.appContext);
            })
            {
                Name = "AetherMeter.CactbotUI",
                IsBackground = true,
            };

            this.uiThread.SetApartmentState(ApartmentState.STA);
            this.uiThread.Start();
            this.threadReady.Wait(TimeSpan.FromSeconds(5));
        }
    }

    private void InvokeOnUiThread(Action action)
    {
        var ctrl = this.marshaler;
        if (ctrl == null || ctrl.IsDisposed || !ctrl.IsHandleCreated)
        {
            return;
        }

        try
        {
            ctrl.BeginInvoke(action);
        }
        catch
        {
            // Ignore races during shutdown.
        }
    }

    public void Dispose()
    {
        if (this.disposed)
        {
            return;
        }

        this.disposed = true;

        var ctrl = this.marshaler;
        if (ctrl != null && !ctrl.IsDisposed && ctrl.IsHandleCreated)
        {
            try
            {
                ctrl.BeginInvoke(new Action(() =>
                {
                    this.overlayForm?.Close();
                    this.overlayForm?.Dispose();
                    this.overlayForm = null;

                    this.configForm?.Close();
                    this.configForm?.Dispose();
                    this.configForm = null;

                    this.appContext?.ExitThread();
                }));
            }
            catch
            {
                // Ignore shutdown race.
            }
        }

        if (this.uiThread is { IsAlive: true })
        {
            this.uiThread.Join(TimeSpan.FromSeconds(2));
        }

        this.threadReady?.Dispose();
    }

    private sealed class OverlayForm : Form
    {
        private readonly Configuration config;
        private readonly string userDataDir;
        private readonly IPluginLog log;
        private readonly Action<string?> setError;
        private readonly WebView2 webView;
        private readonly Panel headerBar;

        private bool webViewReady;
        private string? pendingUrl;
        private bool isLocked;

        public OverlayForm(Configuration config, string userDataDir, IPluginLog log, Action<string?> setError)
        {
            this.config = config;
            this.userDataDir = userDataDir;
            this.log = log;
            this.setError = setError;

            this.Text = "AetherMeter — Cactbot Overlay";
            this.StartPosition = FormStartPosition.Manual;
            this.TopMost = true;
            this.ShowInTaskbar = false;
            this.BackColor = Color.Magenta;
            this.TransparencyKey = Color.Magenta;
            this.MinimumSize = new Size(260, 140);

            this.headerBar = new Panel
            {
                Dock = DockStyle.Top,
                Height = 22,
                BackColor = Color.FromArgb(30, 34, 46),
            };

            var titleLabel = new Label
            {
                Text = "  AetherMeter Cactbot — Drag edges to resize, lock in /am config",
                ForeColor = Color.FromArgb(220, 228, 240),
                Dock = DockStyle.Fill,
                TextAlign = ContentAlignment.MiddleLeft,
                Font = new Font("Segoe UI", 8.5f, FontStyle.Regular),
            };
            this.headerBar.Controls.Add(titleLabel);

            this.webView = new WebView2
            {
                Dock = DockStyle.Fill,
                DefaultBackgroundColor = Color.Transparent,
            };

            this.Controls.Add(this.webView);
            this.Controls.Add(this.headerBar);

            this.Move += (_, _) => SaveBounds();
            this.ResizeEnd += (_, _) => SaveBounds();
            this.FormClosing += (_, e) =>
            {
                if (e.CloseReason == CloseReason.UserClosing)
                {
                    e.Cancel = true;
                    this.Hide();
                    this.config.CactbotEnabled = false;
                    this.config.Save();
                }
            };

            _ = InitWebViewAsync();
        }

        public void ApplyBoundsFromConfig()
        {
            this.Location = new Point(this.config.CactbotX, this.config.CactbotY);
            this.Size = new Size(
                Math.Clamp(this.config.CactbotWidth, 260, 2560),
                Math.Clamp(this.config.CactbotHeight, 140, 1440));
        }

        public void SetLocked(bool locked)
        {
            this.isLocked = locked;
            this.headerBar.Visible = !locked;
            this.FormBorderStyle = locked ? FormBorderStyle.None : FormBorderStyle.SizableToolWindow;

            if (this.IsHandleCreated)
            {
                var exStyle = GetWindowLong(this.Handle, GwlExStyle);
                if (locked)
                {
                    exStyle |= WsExTransparent | WsExLayered | WsExNoActivate | WsExToolWindow;
                }
                else
                {
                    exStyle &= ~(WsExTransparent | WsExNoActivate);
                    exStyle |= WsExToolWindow;
                }

                SetWindowLong(this.Handle, GwlExStyle, exStyle);
            }

            PushCactbotLockState(locked);
        }

        private void PushCactbotLockState(bool locked)
        {
            if (!this.webViewReady || this.webView.CoreWebView2 == null)
            {
                return;
            }

            var lockLiteral = locked ? "true" : "false";
            var script = $$"""
                (function() {
                    try {
                        document.dispatchEvent(new CustomEvent('onOverlayStateUpdate', { detail: { isLocked: {{lockLiteral}} } }));
                        document.documentElement.style.background = 'transparent';
                        if (document.body) {
                            document.body.style.background = 'transparent';
                            document.body.style.overflow = 'hidden';
                        }
                        var audioBtns = document.querySelectorAll('#enable-audio, .enable-audio, button');
                        for (var i = 0; i < audioBtns.length; i++) {
                            var txt = (audioBtns[i].textContent || '').toLowerCase();
                            if (txt.indexOf('audio') !== -1 || txt.indexOf('sound') !== -1) {
                                audioBtns[i].style.display = 'none';
                            }
                        }
                    } catch (e) {}
                })();
                """;
            _ = this.webView.CoreWebView2.ExecuteScriptAsync(script);
        }

        public void Navigate(string url, bool forceReload = false)
        {
            if (this.webViewReady && this.webView.CoreWebView2 != null)
            {
                if (forceReload || !string.Equals(this.webView.Source?.ToString(), url, StringComparison.OrdinalIgnoreCase))
                {
                    this.webView.CoreWebView2.Navigate(url);
                }
            }
            else
            {
                this.pendingUrl = url;
            }
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            SetLocked(this.isLocked);
        }

        private async System.Threading.Tasks.Task InitWebViewAsync()
        {
            try
            {
                Directory.CreateDirectory(this.userDataDir);
                var options = new CoreWebView2EnvironmentOptions("--autoplay-policy=no-user-gesture-required");
                var env = await CoreWebView2Environment.CreateAsync(null, this.userDataDir, options);
                await this.webView.EnsureCoreWebView2Async(env);

                this.webView.CoreWebView2.Settings.AreDefaultContextMenusEnabled = false;
                this.webView.CoreWebView2.Settings.AreDevToolsEnabled = false;
                this.webView.CoreWebView2.NavigationCompleted += (_, _) => PushCactbotLockState(this.isLocked);
                this.webViewReady = true;

                if (!string.IsNullOrWhiteSpace(this.pendingUrl))
                {
                    this.webView.CoreWebView2.Navigate(this.pendingUrl);
                    this.pendingUrl = null;
                }
            }
            catch (Exception ex)
            {
                this.setError($"WebView2 init failed: {ex.Message}");
                this.log.Error(ex, "Cactbot Overlay WebView2 initialization failed");
            }
        }

        private void SaveBounds()
        {
            if (this.WindowState != FormWindowState.Normal || !this.Visible)
            {
                return;
            }

            this.config.CactbotX = this.Location.X;
            this.config.CactbotY = this.Location.Y;
            this.config.CactbotWidth = this.Size.Width;
            this.config.CactbotHeight = this.Size.Height;
            this.config.Save();
        }
    }

    private sealed class ConfigHostForm : Form
    {
        private readonly string userDataDir;
        private readonly IPluginLog log;
        private readonly Action<string?> setError;
        private readonly WebView2 webView;

        private bool webViewReady;
        private string? pendingUrl;

        public ConfigHostForm(string userDataDir, IPluginLog log, Action<string?> setError)
        {
            this.userDataDir = userDataDir;
            this.log = log;
            this.setError = setError;

            this.Text = "AetherMeter — Cactbot Config";
            this.Size = new Size(980, 720);
            this.MinimumSize = new Size(640, 480);
            this.StartPosition = FormStartPosition.CenterScreen;

            this.webView = new WebView2
            {
                Dock = DockStyle.Fill,
            };

            this.Controls.Add(this.webView);

            this.FormClosing += (_, e) =>
            {
                if (e.CloseReason == CloseReason.UserClosing)
                {
                    e.Cancel = true;
                    this.Hide();
                }
            };

            _ = InitWebViewAsync();
        }

        public void Navigate(string url)
        {
            if (this.webViewReady && this.webView.CoreWebView2 != null)
            {
                if (!string.Equals(this.webView.Source?.ToString(), url, StringComparison.OrdinalIgnoreCase))
                {
                    this.webView.CoreWebView2.Navigate(url);
                }
            }
            else
            {
                this.pendingUrl = url;
            }
        }

        private async System.Threading.Tasks.Task InitWebViewAsync()
        {
            try
            {
                Directory.CreateDirectory(this.userDataDir);
                var options = new CoreWebView2EnvironmentOptions("--autoplay-policy=no-user-gesture-required");
                var env = await CoreWebView2Environment.CreateAsync(null, this.userDataDir, options);
                await this.webView.EnsureCoreWebView2Async(env);
                this.webViewReady = true;

                if (!string.IsNullOrWhiteSpace(this.pendingUrl))
                {
                    this.webView.CoreWebView2.Navigate(this.pendingUrl);
                    this.pendingUrl = null;
                }
            }
            catch (Exception ex)
            {
                this.setError($"WebView2 Config init failed: {ex.Message}");
                this.log.Error(ex, "Cactbot Config WebView2 initialization failed");
            }
        }
    }
}
