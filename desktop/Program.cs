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
    private bool imagesPending;
    private DateTime retryImagesAfter;
    private CancellationTokenSource imagePass;
    private LocalizationJob.PreparedBuild preparedBuild;
    private const string ReadyMessage = "汉化完成。现在可以正常启动游戏。";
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
        FormClosing += (_, e) =>
        {
            if (e.CloseReason == CloseReason.UserClosing && !quitting && (enabled || applying))
            {
                e.Cancel = true;
                hiddenInTray = true;
                tray.Visible = true;
                Hide();
            }
            else if (e.CloseReason == CloseReason.UserClosing && applying) e.Cancel = true;
        };
    }

    private void ShowGuide(bool notices)
    {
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
                preparedBuild = check.Prepared;
                var current = check.Outcome;
                if (current?.AlreadyApplied == true && !GameSession.IsRunning("NGM64") &&
                    snapshot == GameSession.ObserveResources(game))
                {
                    StartGuard();
                    prepared = true;
                    guard.Settle(snapshot);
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
        imagePass?.Cancel();
        imagesPending = false;
        enabled = true;
        prepared = false;
        guard.Reset();
        DebugDiagnostics.ResetObservation();
        DebugDiagnostics.Log("GUARD started");
        retryAfter = DateTime.MinValue;
        guardTimer.Interval = LaunchPollMilliseconds;
        guardTimer.Start();
    }

    private async Task CheckGuardAsync()
    {
        if (!enabled) return;
        string game = gamePath;
        DebugDiagnostics.Observe(game);
        if (applying) return;
        if (LocalizationJob.HasSession(game, Reports))
        {
            imagePass?.Cancel();
            using var running = GameSession.FindRunningProcess("DNFM");
            if (running != null)
            {
                sessionSawGame = true;
                guardTimer.Stop();
                try { await running.WaitForExitAsync(); }
                catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
                {
                    // A higher-integrity client may deny a wait handle. Keep the polling fallback.
                    if (!IsDisposed && enabled)
                    {
                        guardTimer.Interval = InGamePollMilliseconds;
                        guardTimer.Start();
                    }
                    return;
                }
                if (IsDisposed || !enabled) return;
                guardTimer.Interval = LaunchPollMilliseconds;
                guardTimer.Start();
                await CheckGuardAsync();
                return;
            }
            guardTimer.Interval = LaunchPollMilliseconds;
            if ((sessionSawGame || DateTime.UtcNow >= sessionLaunchDeadline) && !GameSession.IsRunning("NGM64"))
                await RestoreAfterSessionAsync(game);
            return;
        }
        var updater = GameSession.ObserveUpdater();
        bool updating = updater.Running;
        guardTimer.Interval = updating ? UpdaterPollMilliseconds : LaunchPollMilliseconds;
        var observed = updating ? null : GameSession.ObserveResources(game);
        if (!updating && guard.IsSettled(observed))
        {
            if (imagesPending && imagePass == null && DateTime.UtcNow >= retryImagesAfter &&
                !GameSession.IsRunning("DNFM"))
                _ = ContinueImagesAsync(game, observed);
            return;
        }
        imagePass?.Cancel();
        bool playing = GameSession.IsRunning("DNFM");
        var decision = guard.Observe(updating, playing, observed, updater.HasWindow);
        DebugDiagnostics.Decision(decision, updating, playing);
        switch (decision)
        {
            case GuardSchedule.Action.None: return;
            case GuardSchedule.Action.WaitForUpdater:
                prepared = false;
                retryAfter = DateTime.MinValue;
                UpdateButtons();
                SetStatus("正在等待官方更新完成，不会修改游戏文件。");
                return;
            case GuardSchedule.Action.WaitForGame:
                prepared = false;
                retryAfter = DateTime.MinValue;
                UpdateButtons();
                SetStatus("本次启动已进入游戏，退出后会自动准备汉化。", StatusTone.Warning);
                return;
        }
        bool afterUpdater = decision == GuardSchedule.Action.RefreshAfterUpdater;
        bool beforeGame = decision == GuardSchedule.Action.RefreshBeforeGame;
        if (DateTime.UtcNow < retryAfter) return;
        applying = true;
        DebugDiagnostics.Log($"REFRESH start afterUpdater={afterUpdater} beforeGame={beforeGame} game={playing}");
        UpdateButtons();
        SetStatus("正在检查汉化资源…");
        try
        {
            IProgress<string> progress = new Progress<string>(message => SetStatus(message));
            var result = await LocalizationWorker.RunAsync(new(game, Reports, AfterUpdater: afterUpdater,
                BeforeGame: beforeGame, Prepared: preparedBuild, PrepareOnly: !beforeGame && !afterUpdater), progress.Report);
            preparedBuild = result.Prepared;
            var outcome = result.Outcome;
            string snapshot = GameSession.ObserveResources(game);
            if (outcome == null)
            {
                if (afterUpdater)
                {
                    // The updater can legitimately replace a stamped file.
                    // Never apply an obsolete batch. Stay armed and rebuild
                    // after both the client and the updater are idle.
                    guard.Reset();
                    prepared = false;
                    preparedBuild = null;
                    retryAfter = DateTime.UtcNow.AddSeconds(1);
                    SetStatus("预备资源已失效。游戏和更新器退出后会自动重新准备。", StatusTone.Warning);
                }
                else
                {
                    retryAfter = DateTime.UtcNow.AddMilliseconds(750);
                    SetStatus("等待可应用的预备资源。");
                }
                return;
            }
            prepared = outcome.Summary.ChangedRows > 0;
            if (!beforeGame && !afterUpdater)
            {
                imagesPending = outcome.ImagesPending;
                retryImagesAfter = DateTime.UtcNow.AddSeconds(5);
            }
            DebugDiagnostics.Log($"REFRESH complete alreadyApplied={outcome.AlreadyApplied} translated={outcome.Summary.ChangedRows}");
            if (beforeGame) guard.AppliedBeforeGame();
            else guard.Settle(snapshot);
            bool gameSeen = playing || GameSession.IsRunning("DNFM");
            if (LocalizationJob.HasSession(game, Reports))
            {
                sessionLaunchDeadline = DateTime.UtcNow.AddSeconds(20);
                sessionSawGame = gameSeen;
                retryAfter = DateTime.MinValue;
                DebugDiagnostics.Log($"SESSION applied gameSeen={sessionSawGame}");
            }
            else if (!beforeGame && GameSession.IsRunning("NGM64"))
            {
                guard.UpdaterStarted();
                prepared = false;
                SetStatus("正在等待官方更新完成，不会修改游戏文件。");
                return;
            }
            string readyMessage = !beforeGame && !afterUpdater
                ? outcome.AlreadyApplied
                    ? "检测到上次留下的汉化。请正常启动一次，让更新器恢复原版以建立备份。"
                    : "请从官方启动器进入游戏，助手会在后台运行。"
                : gameSeen ? "已写回汉化。本局已加载的文字不会立即切换。" : ReadyMessage;
            bool missingFont = prepared && outcome.Summary.FallbackRows > 0;
            if (prepared && outcome.ImagesPending)
                readyMessage = "可以启动游戏。剩余图片会在游戏退出后继续处理。";
            if (missingFont)
                readyMessage = $"中文字体未匹配，{outcome.Summary.FallbackRows} 条城镇文字保留韩文。其他汉化可正常使用。";
            SetStatus(prepared ? readyMessage : "当前版本没有可应用的汉化。", prepared && !missingFont ? StatusTone.Success : StatusTone.Warning);
            if (prepared && !Visible)
                tray.ShowBalloonTip(3000, "DNFM 汉化助手", readyMessage, ToolTipIcon.Info);
        }
        catch (Exception ex)
        {
            DebugDiagnostics.Log($"REFRESH failed: {ex}");
            Trace.TraceError("Guard refresh failed: {0}", ex);
            prepared = false;
            if (beforeGame)
            {
                retryAfter = DateTime.UtcNow.AddMilliseconds(750);
                SetStatus("游戏资源暂不可替换，等待下一次检查。", StatusTone.Warning);
            }
            else if (GameSession.IsRunning("NGM64"))
            {
                guard.UpdaterStarted();
                retryAfter = DateTime.MinValue;
                SetStatus("正在等待官方更新完成，不会修改游戏文件。");
            }
            else if (!afterUpdater && GameSession.IsRunning("DNFM"))
            {
                SetStatus("本次启动已进入游戏，退出后会自动准备汉化。", StatusTone.Warning);
            }
            else if (LocalizationWorker.IsMemoryPressure(ex))
            {
                retryAfter = DateTime.UtcNow.AddSeconds(afterUpdater ? 1 : 10);
                SetStatus("系统暂时无法分配内存，将自动重试并复用已保存的进度。", StatusTone.Warning);
            }
            else if (ex is LocalizationJob.ImagePreparationException)
            {
                guard.Reset();
                retryAfter = DateTime.UtcNow.AddSeconds(10);
                SetStatus("图片暂未处理完，已保存进度，将自动重试。", StatusTone.Warning);
            }
            else if (ex is InvalidDataException)
            {
                guard.Settle(GameSession.ObserveResources(game));
                SetStatus(ex.Message.Split(['\r', '\n'], 2)[0], StatusTone.Warning);
            }
            else if (ex is IOException)
            {
                retryAfter = DateTime.UtcNow.AddSeconds(afterUpdater ? 1 : 10);
                SetStatus("暂时无法写入汉化文件，将自动重试。", StatusTone.Warning);
            }
            else
            {
                guard.Settle(GameSession.ObserveResources(game));
                SetStatus("当前版本无法应用汉化，等待游戏更新。", StatusTone.Warning);
            }
        }
        finally
        {
            applying = false;
            UpdateButtons();
        }
        if (prepared) ReleaseIdleMemory();
    }

    private async Task ContinueImagesAsync(string game, string snapshot)
    {
        using var pass = new CancellationTokenSource();
        imagePass = pass;
        SetStatus("正在后台识别新图片，可随时启动游戏。", StatusTone.Success);
        try
        {
            IProgress<string> progress = new Progress<string>(message =>
            {
                if (imagePass == pass && !pass.IsCancellationRequested && !IsDisposed && enabled && game == gamePath)
                    SetStatus("可启动游戏。" + message, StatusTone.Success);
            });
            bool complete = await Task.Run(() => LocalizationJob.FinishImageCache(game, Reports, pass.Token, progress.Report));
            if (pass.IsCancellationRequested || IsDisposed || !enabled || game != gamePath) return;
            if (!complete)
            {
                SetStatus("图片识别进度已保存，稍后自动继续。可以启动游戏。", StatusTone.Success);
                return;
            }
            if (guard.IsSettled(snapshot) && !LocalizationJob.HasSession(game, Reports) &&
                !GameSession.IsRunning("NGM64") && !GameSession.IsRunning("DNFM"))
            {
                guard.Reset(); // Replay the verified cache through the normal preparation checks.
                SetStatus("图片已处理，正在更新汉化缓存。", StatusTone.Success);
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception error)
        {
            DebugDiagnostics.Log($"IMAGE idle pass deferred: {error}");
            if (!pass.IsCancellationRequested && !IsDisposed && enabled && game == gamePath)
                SetStatus("部分图片暂时无法处理，助手会自动重试。可以启动游戏。", StatusTone.Warning);
        }
        finally
        {
            imagePass = null;
            retryImagesAfter = DateTime.UtcNow.AddMinutes(1);
        }
    }

    private async Task RestoreAfterSessionAsync(string game)
    {
        if (DateTime.UtcNow < retryAfter) return;
        restoring = true;
        applying = true;
        UpdateButtons();
        SetStatus("正在还原游戏原版资源…");
        try
        {
            IProgress<string> progress = new Progress<string>(message => SetStatus(message));
            var worker = await LocalizationWorker.RunAsync(new(game, Reports, Restore: true), progress.Report);
            var result = worker.Restored;
            sessionSawGame = false;
            sessionLaunchDeadline = DateTime.MinValue;
            guard.Settle(GameSession.ObserveResources(game));
            if (result == LocalizationJob.RestoreResult.Changed)
            {
                enabled = prepared = false;
                preparedBuild = null;
                guardTimer.Stop();
                ShowWindow();
                SetStatus("游戏文件已变化，未覆盖；请重新开启汉化。", StatusTone.Warning);
            }
            else
            {
                prepared = preparedBuild != null && result != LocalizationJob.RestoreResult.NeedsPreparation;
                retryAfter = DateTime.MinValue;
                SetStatus(prepared ? "原版已还原。助手继续待命，下次启动游戏时自动应用。" :
                    "原版已还原，正在重新准备下次启动的汉化资源。", StatusTone.Success);
                if (!prepared) guard.Reset();
            }
        }
        catch (Exception ex)
        {
            DebugDiagnostics.Log($"SESSION restore failed: {ex}");
            retryAfter = DateTime.UtcNow.AddSeconds(3);
            SetStatus("暂未还原原版脚本，将自动重试。", StatusTone.Warning);
        }
        finally
        {
            restoring = false;
            applying = false;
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

    private void StopGuard()
    {
        if (LocalizationJob.HasSession(gamePath, Reports))
        {
            SetStatus("请等游戏退出并恢复原版后再停止守护。", StatusTone.Warning);
            return;
        }
        enabled = prepared = false;
        imagePass?.Cancel();
        guardTimer.Stop();
        DebugDiagnostics.Log("GUARD stopped");
        SetStatus("已停止后台守护。");
        UpdateButtons();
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
            imagePass?.Cancel();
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
        tray.Visible = enabled || hiddenInTray;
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
        view.ShowState(new(ready, finding, gamePath, applying, restoring, enabled, prepared,
            imagesPending, statusMessage, statusTone));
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
