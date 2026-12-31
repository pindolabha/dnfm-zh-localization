using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;

internal static class Program
{
    [STAThread]
    private static void Main(string[] args)
    {
        if (args is ["--export-build-inputs", var destination])
        {
            try { LocalizationJob.ExportBuildInputs(destination); }
            catch (Exception ex)
            {
                Console.Error.WriteLine(ex.Message);
                Environment.ExitCode = 1;
            }
            return;
        }
        if (args is [LocalizationWorker.Switch])
        {
            LocalizationWorker.Serve();
            return;
        }
        ApplicationConfiguration.Initialize();
        using var instance = new Mutex(true, @"Local\DNFM-Localization-Desktop", out bool firstInstance);
        if (!firstInstance)
        {
            MessageBox.Show("汉化程序已运行。请检查任务栏右下角的托盘图标。", "DNFM 汉化助手");
            return;
        }
        DebugDiagnostics.Start(LocalizationJob.AppData);
        using var window = new MainForm();
        Application.Run(window);
        DebugDiagnostics.Log("DEBUG EXIT");
    }
}

internal sealed class MainForm : Form
{
    private static readonly string Preferences = Path.Combine(LocalizationJob.AppData, "desktop-preferences.json");
    private const int LaunchPollMilliseconds = 400;
    private const int UpdaterPollMilliseconds = 100;
    private const int InGamePollMilliseconds = 2000;

    private readonly AssistantView view;
    private string statusMessage = "正在检查常用安装位置…";
    private StatusTone statusTone;
    private int lastDpi, lastPercent;
    private bool restoring;
    private bool watchingGame;
    private string handoffSnapshot;
    private bool watchForDelayedGame;
    private PauseReason pause;
    private long waitUntilIdle;
    private string pauseDetail;
    private const int HandoffGraceMilliseconds = 1200;
    private CancellationTokenSource preparation;
    private readonly System.Windows.Forms.Timer guardTimer = new() { Interval = LaunchPollMilliseconds };
    private readonly GuardSchedule guard = new();
    private readonly Icon appIcon = new(typeof(MainForm).Assembly.GetManifestResourceStream("AssistantIcon"));
    private readonly NotifyIcon tray = new() { Text = "DNFM 汉化助手" };
    private readonly ContextMenuStrip trayMenu = new();
    private readonly bool ready = LocalizationJob.HasBundledMemory;
    private string gamePath;
    private bool finding;
    private bool applying;
    private bool enabled;
    private bool prepared;
    private bool quitting;
    private bool hiddenInTray;
    private DateTime retryAfter;
    private DateTime sessionLaunchDeadline;
    private bool sessionSawGame;
    private LocalizationJob.PreparedBuild preparedBuild;
    private const string ReadyMessage = "汉化已应用，游戏退出后会自动还原。";
    private readonly string Reports;

    internal MainForm(string reports = null)
    {
        Reports = reports ?? Path.Combine(LocalizationJob.AppData, "reports");
        Icon = appIcon;
        tray.Icon = Icon;
        Text = "DNFM 汉化助手";
#if DEBUG
        Text += " [Debug]";
#endif
        StartPosition = FormStartPosition.CenterScreen;
        AutoScaleMode = AutoScaleMode.None;
        MaximizeBox = false;
        Font = new Font("Microsoft YaHei UI", 10.5f);
        view = new AssistantView(appIcon);
        AutoScroll = true;
        Controls.Add(view);
        trayMenu.ShowImageMargin = false;
        trayMenu.Font = Font;
        ApplyAppearance();
        Layout += (_, _) => ArrangeView();
        Resize += (_, _) => view.SyncAnimation();
        DpiChanged += (_, _) => BeginInvoke(ApplyAppearance);
        view.Guide.Click += (_, _) => ShowGuide(false);

        finding = ready;
        UpdateButtons();
        if (!ready) SetStatus("此版本缺少内置译文，请使用完整的桌面版。", StatusTone.Warning);
        Shown += async (_, _) => { if (ready && gamePath == null) await FindGameAsync(); };
        view.Browse.Click += (_, _) => ChooseGameDirectory();
        view.Primary.Click += async (_, _) =>
        {
            if (gamePath == null) ChooseGameDirectory();
            else if (enabled) StopGuard();
            else await EnableAsync();
        };
        guardTimer.Tick += async (_, _) => await CheckGuardAsync();
        HelpRequested += (_, e) => { e.Handled = true; ShowGuide(false); };
        trayMenu.Items.Add("打开窗口", null, (_, _) => ShowWindow());
        trayMenu.Items.Add("使用说明", null, (_, _) => ShowGuide(false));
        trayMenu.Items.Add("第三方许可", null, (_, _) => ShowGuide(true));
        trayMenu.Items.Add(new ToolStripSeparator());
        trayMenu.Items.Add("退出程序", null, (_, _) =>
        {
            if (applying) { ShowWindow(); return; }
            if (gamePath != null && LocalizationJob.HasSession(gamePath, Reports))
            {
                ShowWindow();
                SetStatus("游戏退出并恢复原版后，可从托盘退出助手。");
                return;
            }
            quitting = true;
            Close();
        });
        tray.ContextMenuStrip = trayMenu;
        tray.DoubleClick += (_, _) => ShowWindow();
        tray.BalloonTipClicked += (_, _) => ShowWindow();
        // Keep the exit menu available even with the main window open and guard off.
        tray.Visible = true;
        FormClosing += (_, e) =>
        {
            if (e.CloseReason == CloseReason.UserClosing && !quitting && (enabled || applying || pause != PauseReason.None))
            {
                e.Cancel = true;
                hiddenInTray = true;
                Hide();
            }
            else if (e.CloseReason == CloseReason.UserClosing && applying) e.Cancel = true;
        };
    }

    private void ShowGuide(bool notices)
    {
        if (pause != PauseReason.None) return;
        var work = Screen.FromControl(this).WorkingArea;
        using var dialog = new Form
        {
            Text = notices ? "第三方许可" : "汉化助手使用说明",
            Icon = Icon, StartPosition = FormStartPosition.CenterScreen,
            Size = new Size(Math.Min(LogicalToDeviceUnits(670), work.Width), Math.Min(LogicalToDeviceUnits(510), work.Height)),
            MinimumSize = LogicalToDeviceUnits(new Size(360, 240)), Font = Font,
            Padding = new Padding(LogicalToDeviceUnits(22)), BackColor = view.Theme.Surface, ForeColor = view.Theme.Ink
        };
        string content;
        try { content = LocalizationJob.HelpText(notices); }
        catch (Exception ex) when (ex is IOException or InvalidDataException)
        {
            content = "此版本没有可读取的内置说明。请使用完整的桌面发布版。";
        }
        dialog.Controls.Add(new RichTextBox
        {
            Dock = DockStyle.Fill, ReadOnly = true, BackColor = view.Theme.Surface, ForeColor = view.Theme.Ink,
            DetectUrls = false, Text = content, BorderStyle = BorderStyle.None
        });
        dialog.KeyPreview = true;
        dialog.KeyDown += (_, e) => { if (e.KeyCode == Keys.Escape) dialog.Close(); };
        dialog.HandleCreated += (_, _) => view.Theme.MatchCaption(dialog);
        dialog.ShowDialog(this);
    }

    private void ApplyAppearance()
    {
        if (view == null || IsDisposed || Disposing) return;
        int dpi = DeviceDpi;
        int percent = Math.Clamp(AssistantTheme.Setting("Accessibility", "TextScaleFactor", 100), 100, 225);
        bool metricsChanged = dpi != lastDpi || percent != lastPercent;
        var theme = AssistantTheme.Current();
        const uint GetClientAreaAnimation = 0x1042;
        bool motion = !SystemParametersInfo(GetClientAreaAnimation, 0, out bool effects, 0) || effects;
        SuspendLayout();
        BackColor = theme.Canvas;
        ForeColor = theme.Ink;
        theme.StyleMenu(trayMenu);
        view.SetAppearance(theme, dpi, percent, motion);
        if (IsHandleCreated) theme.MatchCaption(this);
        if (metricsChanged)
        {
            lastDpi = dpi;
            lastPercent = percent;
            var work = (IsHandleCreated ? Screen.FromControl(this) : Screen.FromPoint(Cursor.Position)).WorkingArea;
            int w = Math.Min(work.Width - LogicalToDeviceUnits(32), view.IdealWidth);
            int h = Math.Min(work.Height - LogicalToDeviceUnits(64), view.Measure(w));
            MinimumSize = Size.Empty;
            ClientSize = new Size(w, h);
            MinimumSize = SizeFromClientSize(new Size(Math.Min(w, view.CompactWidth), h));
        }
        ResumeLayout(true);
        ArrangeView();
    }

    private void ArrangeView()
    {
        if (view == null || IsDisposed || Disposing || WindowState == FormWindowState.Minimized) return;
        int available = ClientSize.Width;
        int w = Math.Min(available, view.MaximumWidth);
        int h = view.Measure(w);
        if (h > ClientSize.Height && !VerticalScroll.Visible)
        {
            available -= SystemInformation.VerticalScrollBarWidth;
            w = Math.Min(available, view.MaximumWidth);
            h = view.Measure(w);
        }
        view.SetBounds(Math.Max(0, (available - w) / 2), AutoScrollPosition.Y + Math.Max(0, (ClientSize.Height - h) / 2), w, h);
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        view?.Theme.MatchCaption(this);
    }

    protected override void WndProc(ref Message m)
    {
        base.WndProc(ref m);
        const int SettingsChanged = 0x1A, ThemeChanged = 0x031A;
        if ((m.Msg is SettingsChanged or ThemeChanged) && IsHandleCreated && view != null)
            BeginInvoke(ApplyAppearance);
    }

    [DllImport("user32.dll", EntryPoint = "SystemParametersInfoW")]
    private static extern bool SystemParametersInfo(uint action, uint param, out bool result, uint flags);

    private async Task FindGameAsync()
    {
        try
        {
            var result = await Task.Run(() => GameDirectory.Detect(LoadGamePath()));
            if (IsDisposed) return;
            gamePath = result.Path;
            SetStatus(result.Multiple ? "找到了多个游戏目录，请选择要汉化的版本。" : gamePath == null ?
                "未找到游戏，请选择包含 DNFM.exe 的文件夹。" : "开启后自动翻译韩服游戏中的文字和图片。", result.Multiple ? StatusTone.Warning : StatusTone.Normal);
        }
        catch (Exception ex)
        {
            Trace.TraceWarning("Directory detection failed: {0}", ex);
            if (!IsDisposed) SetStatus("无法自动找到游戏，请手动选择目录。", StatusTone.Warning);
        }
        finally
        {
            finding = false;
            if (!IsDisposed) UpdateButtons();
        }
        if (!IsDisposed && gamePath != null && LocalizationJob.HasSession(gamePath, Reports))
        {
            StartGuard();
            UpdateButtons();
            SetStatus("已接管上次游戏，退出后会自动还原原版。", StatusTone.Success);
            sessionLaunchDeadline = DateTime.UtcNow;
            await CheckGuardAsync();
        }
    }

    private void ChooseGameDirectory()
    {
        using var dialog = new FolderBrowserDialog { Description = "选择游戏安装目录", SelectedPath = gamePath ?? "", ShowNewFolderButton = false };
        if (dialog.ShowDialog(this) != DialogResult.OK) return;
        if (GameDirectory.Verify(dialog.SelectedPath) is not { } verified)
        {
            SetStatus("未找到游戏，请重新选择安装目录。", StatusTone.Warning);
            return;
        }
        gamePath = verified;
        SaveGamePath();
        UpdateButtons();
        SetStatus("目录已确认，关闭游戏和更新器后即可汉化。");
    }

    private async Task EnableAsync()
    {
        if (pause != PauseReason.None || applying) return;
        if (GameSession.IsRunning("NGM64") || (watchForDelayedGame && GameSession.IsRunning("DNFM")))
        {
            PauseGuard(PauseReason.Updated);
            return;
        }
        if (GameDirectory.Verify(gamePath) is not { } game)
        {
            gamePath = null;
            UpdateButtons();
            SetStatus("游戏目录不可用，请重新选择。", StatusTone.Warning);
            return;
        }
        DebugDiagnostics.Log($"ENABLE game={game}");
        applying = true;
        UpdateButtons();
        SetStatus("正在检查汉化资源…");
        try
        {
            if (!GameSession.IsRunning("NGM64") && GameSession.IsRunning("DNFM"))
            {
                string snapshot = GameSession.ObserveResources(game);
                var check = await LocalizationWorker.RunAsync(new(game, Reports, VerifyOnly: true));
                var current = check.Outcome;
                if (current?.AlreadyApplied == true && !GameSession.IsRunning("NGM64") &&
                    snapshot == GameSession.ObserveResources(game))
                {
                    StartGuard();
                    preparedBuild = check.Prepared;
                    prepared = true;
                    guard.Settle(snapshot, prepared: true);
                    SetStatus("汉化已开启，守护在后台运行。", StatusTone.Success);
                    return;
                }
                if (!GameSession.IsRunning("NGM64") && GameSession.IsRunning("DNFM"))
                {
                    ShowWindow();
                    if (MessageBox.Show(this, "需要先关闭游戏才能准备或应用汉化资源。确认后会尝试正常关闭；如果游戏没有退出，将强制关闭。未保存的进度可能丢失。\n\n现在关闭游戏吗？", "确认关闭游戏", MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.Yes)
                    {
                        SetStatus("未开启汉化。可以退出游戏后再试。");
                        return;
                    }
                    SetStatus("正在关闭游戏…");
                    await Task.Run(() => GameSession.CloseSelectedGameAsync(game));
                }
            }
            StartGuard();
        }
        catch (GameSession.CloseGameException ex)
        {
            DebugDiagnostics.Log($"ENABLE failed: {ex}");
            Trace.TraceWarning("Game close failed: {0}", ex);
            SetStatus(ex.Message, StatusTone.Warning);
        }
        catch (Exception ex) when (LocalizationWorker.IsMemoryPressure(ex))
        {
            // Verification can fail before the worker starts. Leave the client
            // alone and let the guard prepare when the directory is idle.
            StartGuard();
            retryAfter = DateTime.UtcNow.AddSeconds(10);
            SetStatus("系统暂时无法分配内存，助手会在空闲时自动重试。", StatusTone.Warning);
        }
        catch (Exception ex)
        {
            DebugDiagnostics.Log($"ENABLE failed: {ex}");
            Trace.TraceError("Enable failed: {0}", ex);
            SetStatus("未开启汉化。请手动关闭游戏后重试。", StatusTone.Warning);
        }
        finally
        {
            applying = false;
            UpdateButtons();
        }
        await CheckGuardAsync();
    }

    private void StartGuard()
    {
        pause = PauseReason.None;
        watchForDelayedGame = false;
        handoffSnapshot = null;
        sessionSawGame = false;
        sessionLaunchDeadline = DateTime.MinValue;
        preparedBuild = null;
        enabled = true;
        prepared = false;
        guard.Reset();
        DebugDiagnostics.ResetObservation();
        DebugDiagnostics.Log("GUARD started");
        retryAfter = DateTime.MinValue;
        guardTimer.Interval = LaunchPollMilliseconds;
        guardTimer.Start();
    }

    private bool HandoffUnchanged(string game)
    {
        try { return GameSession.ObserveResources(game) == handoffSnapshot; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }

    private async Task CheckGuardAsync()
    {
        if (IsDisposed) return;
        if (!enabled && pause == PauseReason.None)
        {
            // A slow client may appear after the launcher has already exited.
            // Keep this check read-only. Only a manual click can arm the guard.
            if (watchForDelayedGame && !applying && (GameSession.IsRunning("NGM64") || GameSession.IsRunning("DNFM")))
                PauseGuard(PauseReason.Updated);
            return;
        }
        string game = gamePath;
        DebugDiagnostics.Observe(game);
        if (applying)
        {
            if (enabled && preparation != null &&
                (GameSession.IsRunning("NGM64") || GameSession.IsRunning("DNFM")))
                PauseGuard(PauseReason.Updated);
            return;
        }
        var updater = GameSession.ObserveUpdater();
        bool updating = updater.Running;
        bool active = LocalizationJob.HasSession(game, Reports);
        if (pause != PauseReason.None)
        {
            bool gameOpen = GameSession.IsRunning("DNFM");
            if (updating || gameOpen || !active || Environment.TickCount64 < waitUntilIdle)
                ShowPause(updating, gameOpen);
            else await RestoreAfterSessionAsync(game);
            return;
        }
        if (active)
        {
            // A hidden updater can resume downloading after a normal handoff.
            // Continue checking until it exits, including the final poll.
            if ((updating && (handoffSnapshot == null || updater.HasWindow)) ||
                (handoffSnapshot != null && !HandoffUnchanged(game)))
            {
                PauseGuard(PauseReason.Updated);
                return;
            }
            if (!updating) handoffSnapshot = null;
            if (watchingGame)
            {
                guardTimer.Interval = updating ? UpdaterPollMilliseconds : InGamePollMilliseconds;
                return;
            }
            using var running = GameSession.FindRunningProcess("DNFM");
            if (running != null)
            {
                sessionSawGame = true;
                watchingGame = true;
                // Retain a slow updater check while waiting for the precise exit event.
                guardTimer.Interval = updating ? UpdaterPollMilliseconds : InGamePollMilliseconds;
                try { await running.WaitForExitAsync(); }
                catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
                {
                    // A higher-integrity client can deny a wait handle. Keep polling.
                    return;
                }
                finally { watchingGame = false; }
                if (IsDisposed || (!enabled && pause == PauseReason.None)) return;
                guardTimer.Interval = LaunchPollMilliseconds;
                await CheckGuardAsync();
                return;
            }
            guardTimer.Interval = updating ? UpdaterPollMilliseconds : LaunchPollMilliseconds;
            if ((sessionSawGame || DateTime.UtcNow >= sessionLaunchDeadline) && !updating)
                await RestoreAfterSessionAsync(game);
            return;
        }
        guardTimer.Interval = updating ? UpdaterPollMilliseconds : LaunchPollMilliseconds;
        string observed;
        try { observed = GameSession.ObserveResources(game); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            PauseGuard(PauseReason.Rejected);
            return;
        }
        if (!updating && guard.IsSettled(observed)) return;
        bool playing = GameSession.IsRunning("DNFM");
        var decision = guard.Observe(updating, playing, observed, updater.HasWindow);
        DebugDiagnostics.Decision(decision, updating, playing);
        switch (decision)
        {
            case GuardSchedule.Action.None: return;
            case GuardSchedule.Action.RequireRestart:
                PauseGuard(PauseReason.Updated);
                return;
            case GuardSchedule.Action.WaitForUpdater:
                if (!guard.Armed)
                {
                    PauseGuard(PauseReason.Updated);
                    return;
                }
                prepared = false;
                retryAfter = DateTime.MinValue;
                const string checking = "正在等待官方启动器检查更新…";
                if (statusMessage != checking)
                {
                    UpdateButtons();
                    SetStatus(checking);
                }
                return;
            case GuardSchedule.Action.WaitForGame:
                PauseGuard(PauseReason.Rejected);
                return;
        }
        bool afterUpdater = decision == GuardSchedule.Action.RefreshAfterUpdater;
        bool beforeGame = decision == GuardSchedule.Action.RefreshBeforeGame;
        bool preparing = !beforeGame && !afterUpdater;
        if (preparing)
        {
            prepared = false;
            preparedBuild = null;
        }
        if (DateTime.UtcNow < retryAfter) return;
        using var cancel = preparing ? new CancellationTokenSource() : null;
        preparation = cancel;
        applying = true;
        DebugDiagnostics.Log($"REFRESH start afterUpdater={afterUpdater} beforeGame={beforeGame} game={playing}");
        UpdateButtons();
        SetStatus("正在检查汉化资源…");
        try
        {
            IProgress<string> progress = new Progress<string>(message =>
            {
                if (applying && !IsDisposed && enabled && game == gamePath) SetStatus(message);
            });
            long launchRevision = GameSession.ResourceRevision;
            var result = await LocalizationWorker.RunAsync(new(game, Reports, AfterUpdater: afterUpdater,
                BeforeGame: beforeGame, Prepared: preparedBuild, PrepareOnly: preparing), progress.Report,
                cancel?.Token ?? default, launchSnapshot: preparing ? null : observed);
            if (!enabled || pause != PauseReason.None) return;
            var outcome = result.Outcome;
            string snapshot = GameSession.ObserveResources(game);
            if (launchRevision != GameSession.ResourceRevision ||
                (preparing && (snapshot != observed || GameSession.IsRunning("NGM64") || GameSession.IsRunning("DNFM"))))
            {
                PauseGuard(PauseReason.Updated);
                return;
            }
            // A rejected launch never enters the automatic preparation/retry path.
            if (outcome == null)
            {
                PauseGuard(PauseReason.Rejected);
                return;
            }
            prepared = outcome.Summary is { ChangedRows: > 0, FallbackRows: 0 };
            preparedBuild = prepared ? result.Prepared : null;
            DebugDiagnostics.Log($"REFRESH complete alreadyApplied={outcome.AlreadyApplied} translated={outcome.Summary.ChangedRows}");
            if (beforeGame) guard.AppliedBeforeGame();
            else guard.Settle(snapshot, prepared);
            bool gameSeen = playing || GameSession.IsRunning("DNFM");
            if (LocalizationJob.HasSession(game, Reports))
            {
                sessionLaunchDeadline = DateTime.UtcNow.AddSeconds(20);
                sessionSawGame = gameSeen;
                handoffSnapshot = beforeGame && GameSession.IsRunning("NGM64") ? snapshot : null;
                retryAfter = DateTime.MinValue;
                DebugDiagnostics.Log($"SESSION applied gameSeen={sessionSawGame}");
            }
            else if (!beforeGame && GameSession.IsRunning("NGM64"))
            {
                PauseGuard(PauseReason.Updated);
                return;
            }
            string readyMessage = preparing
                ? "请从官方启动器进入游戏，助手会在后台运行。"
                : playing ? "汉化已应用。若仍显示韩文，请退出游戏后重新启动。" : ReadyMessage;
            SetStatus(prepared ? readyMessage : "当前版本没有可应用的汉化。", prepared ? StatusTone.Success : StatusTone.Warning);
            if (prepared && !Visible)
                tray.ShowBalloonTip(3000, "DNFM 汉化助手", readyMessage, ToolTipIcon.Info);
        }
        catch (Exception ex)
        {
            DebugDiagnostics.Log($"REFRESH failed: {ex}");
            Trace.TraceError("Guard refresh failed: {0}", ex);
            prepared = false;
            if (pause != PauseReason.None) return;
            if (!preparing)
            {
                PauseGuard(PauseReason.Rejected);
                return;
            }
            if (GameSession.IsRunning("NGM64") || GameSession.IsRunning("DNFM"))
            {
                PauseGuard(PauseReason.Updated);
                return;
            }
            if (LocalizationWorker.IsMemoryPressure(ex))
            {
                retryAfter = DateTime.UtcNow.AddSeconds(10);
                SetStatus("系统暂时无法分配内存，将自动重试并复用已保存的进度。", StatusTone.Warning);
            }
            else if (ex is LocalizationJob.ImagePreparationException)
            {
                guard.Reset();
                retryAfter = DateTime.UtcNow.AddSeconds(10);
                SetStatus(ex.Message.Contains("组件下载或校验失败")
                    ? "图片组件下载或校验失败，请检查网络和磁盘空间，助手会自动重试。"
                    : "图片处理尚未完成，助手会自动重试。请先不要启动游戏。", StatusTone.Warning);
            }
            else if (ex is InvalidDataException)
            {
                PauseGuard(PauseReason.Rejected, ex.Message.Split(['\r', '\n'], 2)[0]);
            }
            else if (ex is IOException)
            {
                retryAfter = DateTime.UtcNow.AddSeconds(10);
                SetStatus("暂时无法写入汉化文件，将自动重试。", StatusTone.Warning);
            }
            else
            {
                PauseGuard(PauseReason.Rejected);
            }
        }
        finally
        {
            preparation = null;
            applying = false;
            if (pause != PauseReason.None)
                ShowPause(GameSession.IsRunning("NGM64"), GameSession.IsRunning("DNFM"));
            UpdateButtons();
        }
        if (prepared) ReleaseIdleMemory();
    }

    private async Task RestoreAfterSessionAsync(string game)
    {
        if (DateTime.UtcNow < retryAfter) return;
        prepared = false;
        restoring = true;
        applying = true;
        UpdateButtons();
        SetStatus("正在还原游戏原版资源…");
        try
        {
            IProgress<string> progress = new Progress<string>(message =>
            {
                if (!IsDisposed && restoring && pause == PauseReason.None) SetStatus(message);
            });
            var worker = await LocalizationWorker.RunAsync(new(game, Reports, Restore: true,
                Rearm: pause == PauseReason.None), progress.Report);
            var result = worker.Restored;
            sessionSawGame = false;
            handoffSnapshot = null;
            sessionLaunchDeadline = retryAfter = DateTime.MinValue;
            if (result == LocalizationJob.RestoreResult.Changed) pause = PauseReason.Updated;
            if (pause != PauseReason.None || result == LocalizationJob.RestoreResult.NeedsPreparation)
            {
                PauseGuard(pause == PauseReason.None ? PauseReason.Rejected : pause);
                return;
            }
            prepared = preparedBuild != null && result is LocalizationJob.RestoreResult.Restored or LocalizationJob.RestoreResult.AlreadyOriginal;
            SetStatus(prepared ? "原版已还原。助手继续待命，下次启动游戏时自动应用。" :
                "原版已还原，正在重新准备下次启动的汉化资源。", prepared ? StatusTone.Success : StatusTone.Normal);
            if (prepared) guard.Settle(GameSession.ObserveResources(game), prepared: true);
            else guard.Reset();
        }
        catch (Exception ex)
        {
            DebugDiagnostics.Log($"SESSION restore failed: {ex}");
            if (pause == PauseReason.None) PauseGuard(PauseReason.Rejected);
            retryAfter = DateTime.UtcNow.AddSeconds(3);
            SetStatus("守护已停止。请关闭游戏和更新器，助手会重试还原上次写入的文件。", StatusTone.Warning);
        }
        finally
        {
            restoring = false;
            applying = false;
            if (pause != PauseReason.None && !LocalizationJob.HasSession(game, Reports))
                ShowPause(GameSession.IsRunning("NGM64"), GameSession.IsRunning("DNFM"));
            UpdateButtons();
        }
        if (prepared) ReleaseIdleMemory();
    }

    private void ReleaseIdleMemory()
    {
        BeginInvoke(() =>
        {
            if (applying || IsDisposed) return;
            using var self = Process.GetCurrentProcess();
            EmptyWorkingSet(self.Handle);
        });
    }

    [DllImport("psapi.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EmptyWorkingSet(IntPtr process);

    private enum PauseReason { None, Manual, Updated, Rejected }

    private void StopGuard() => PauseGuard(PauseReason.Manual);

    private void PauseGuard(PauseReason reason, string detail = null)
    {
        // Drop launch permission immediately. A previous write, if any, still
        // belongs to this assistant and must be cleaned up when both apps exit.
        enabled = prepared = false;
        preparedBuild = null;
        guard.Reset();
        pause = reason;
        pauseDetail = detail;
        // There can be a gap between the patcher exiting and the client
        // appearing. Keep the button blocked through that handoff.
        waitUntilIdle = !restoring && reason != PauseReason.Manual
            ? Environment.TickCount64 + HandoffGraceMilliseconds : 0;
        preparation?.Cancel();
        retryAfter = sessionLaunchDeadline = DateTime.MinValue;
        sessionSawGame = false;
        handoffSnapshot = null;
        guardTimer.Interval = LaunchPollMilliseconds;
        guardTimer.Start();
        DebugDiagnostics.Log($"GUARD paused: {reason}");
        UpdateButtons();
        ShowPause(GameSession.IsRunning("NGM64"), GameSession.IsRunning("DNFM"));
    }

    private void ShowPause(bool updating, bool playing)
    {
        if (playing) watchForDelayedGame = false;
        else if (updating && pause != PauseReason.Manual) watchForDelayedGame = true;
        if (updating || playing) waitUntilIdle = Environment.TickCount64 + HandoffGraceMilliseconds;
        string message;
        if (updating)
            message = "请等待更新完成，然后退出游戏和更新器。";
        else if (playing)
            message = "请退出游戏，等「开启汉化」按钮亮起后再点击。";
        else if (applying)
            message = "正在停止本次任务，请稍候。";
        else if (Environment.TickCount64 < waitUntilIdle)
            message = "正在确认游戏和更新器都已退出…";
        else if (LocalizationJob.HasSession(gamePath, Reports))
            message = "已暂停汉化，正在等待检查上次写入的文件。";
        else
        {
            FinishPause();
            return;
        }
        if (statusMessage != message) SetStatus(message, StatusTone.Warning);
    }

    private void FinishPause()
    {
        var reason = pause;
        pause = PauseReason.None;
        if (!watchForDelayedGame) guardTimer.Stop();
        enabled = prepared = false;
        preparedBuild = null;
        guard.Reset();
        sessionSawGame = false;
        handoffSnapshot = null;
        retryAfter = sessionLaunchDeadline = DateTime.MinValue;
        var message = pauseDetail ?? (reason switch
        {
            PauseReason.Manual => "已停止守护。需要时请点击「开启汉化」。",
            PauseReason.Updated => "游戏和更新器已退出，请重新点击「开启汉化」。",
            _ => "本次汉化已停止。请确认更新完成，重新点击「开启汉化」。"
        });
        pauseDetail = null;
        waitUntilIdle = 0;
        SetStatus(message, reason == PauseReason.Manual ? StatusTone.Normal : StatusTone.Warning);
        UpdateButtons();
        if (hiddenInTray) tray.ShowBalloonTip(3000, "DNFM 汉化助手", message, ToolTipIcon.Info);
    }

    private void ShowWindow()
    {
        hiddenInTray = false;
        Show();
        if (WindowState == FormWindowState.Minimized) WindowState = FormWindowState.Normal;
        Activate();
        UpdateButtons();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            guardTimer.Dispose();
            tray.Dispose();
            trayMenu.Dispose();
        }
        base.Dispose(disposing);
        if (disposing) appIcon?.Dispose();
    }

    private void UpdateButtons()
    {
        RefreshView();
        tray.Text = prepared ? "DNFM 汉化助手 · 已开启" : "DNFM 汉化助手";
    }

    private void SetStatus(string message, StatusTone tone = StatusTone.Normal)
    {
        statusMessage = message;
        statusTone = tone;
        RefreshView();
    }

    private void RefreshView()
    {
        if (IsDisposed || Disposing) return;
        view.ShowState(new(ready, finding, gamePath, applying, restoring, enabled, prepared, statusMessage, statusTone,
            WaitingForExit: pause != PauseReason.None, CanCancel: preparation != null));
        ArrangeView();
    }

    private sealed record Paths(string GameRoot);

    private static string LoadGamePath()
    {
        try
        {
            if (File.Exists(Preferences))
                return JsonSerializer.Deserialize<Paths>(File.ReadAllText(Preferences), LocalizationJob.Json)?.GameRoot;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { }
        return null;
    }

    private void SaveGamePath()
    {
        try
        {
            Directory.CreateDirectory(LocalizationJob.AppData);
            File.WriteAllText(Preferences, JsonSerializer.Serialize(new Paths(gamePath), LocalizationJob.Json));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }
}
