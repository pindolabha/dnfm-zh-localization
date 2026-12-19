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
    private static readonly Color Ink = Color.FromArgb(29, 43, 51);
    private static readonly Color Muted = Color.FromArgb(72, 91, 100);
    private static readonly Color Accent = Color.FromArgb(0, 105, 95);
    private static readonly Color Warning = Color.FromArgb(153, 62, 26);
    private static readonly Color Canvas = Color.FromArgb(243, 247, 249);
    private static readonly string Preferences = Path.Combine(LocalizationJob.AppData, "desktop-preferences.json");
    private const int LaunchPollMilliseconds = 400;
    private const int UpdaterPollMilliseconds = 100;
    private const int InGamePollMilliseconds = 2000;

    private readonly Button apply = MakeButton("开启汉化", true);
    private readonly Label mode = MakeLabel("未开启", 9, FontStyle.Bold);
    private readonly System.Windows.Forms.Timer guardTimer = new() { Interval = LaunchPollMilliseconds };
    private readonly GuardSchedule guard = new();
    private readonly Icon appIcon = Icon.ExtractAssociatedIcon(Application.ExecutablePath);
    private readonly NotifyIcon tray = new() { Text = "DNFM 汉化助手" };
    private readonly ContextMenuStrip trayMenu = new();
    private readonly Button chooseDirectory = MakeButton("选择目录…", false);
    private readonly Label directoryState = MakeLabel("正在查找…", 11, FontStyle.Bold);
    private readonly Label status = MakeLabel("正在检查常用安装位置…", 10);
    private readonly ToolTip directoryTip = new();
    private readonly ProgressBar progress = new() { Dock = DockStyle.Bottom, Height = 4, Style = ProgressBarStyle.Marquee, Visible = false };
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
        Icon = appIcon ?? SystemIcons.Application;
        tray.Icon = Icon;
        Text = "DNFM 汉化助手";
#if DEBUG
        Text += " [Debug]";
#endif
        StartPosition = FormStartPosition.CenterScreen;
        Font = new Font("Microsoft YaHei UI", 10F);
        AutoScaleMode = AutoScaleMode.Font;
        ClientSize = new Size(488, 312);
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;
        BackColor = Canvas;
        ForeColor = Ink;

        var layout = new TableLayoutPanel { Dock = DockStyle.Fill, Padding = new Padding(24, 18, 24, 16), ColumnCount = 1, RowCount = 4 };
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 76));
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 92));
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 68));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        Controls.Add(layout);

        var header = new Panel { Dock = DockStyle.Fill, Margin = Padding.Empty };
        var eyebrow = MakeLabel("DNFM  /  韩服 Windows", 9, FontStyle.Bold);
        eyebrow.Location = new Point(0, 2);
        eyebrow.ForeColor = Accent;
        var title = MakeLabel("游戏文字汉化", 23, FontStyle.Bold);
        title.Location = new Point(-3, 23);
        mode.Anchor = AnchorStyles.Top | AnchorStyles.Right;
        mode.Location = new Point(345, 2);
        header.Controls.AddRange([eyebrow, title, mode]);
        layout.Controls.Add(header, 0, 0);

        var card = new TableLayoutPanel { Dock = DockStyle.Fill, BackColor = Color.White, Margin = new Padding(0, 0, 0, 6),
            Padding = new Padding(14, 9, 12, 9), ColumnCount = 2, RowCount = 2 };
        card.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        card.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        card.RowStyles.Add(new RowStyle(SizeType.Percent, 45));
        card.RowStyles.Add(new RowStyle(SizeType.Percent, 55));
        var directoryLabel = MakeLabel("游戏目录", 9);
        directoryLabel.ForeColor = Muted;
        directoryLabel.Anchor = AnchorStyles.Left | AnchorStyles.Bottom;
        directoryState.AutoSize = false;
        directoryState.Dock = DockStyle.Fill;
        directoryState.AutoEllipsis = true;
        directoryState.Anchor = AnchorStyles.Left | AnchorStyles.Right | AnchorStyles.Top;
        chooseDirectory.Anchor = AnchorStyles.Right;
        card.Controls.Add(directoryLabel, 0, 0);
        card.Controls.Add(directoryState, 0, 1);
        card.Controls.Add(chooseDirectory, 1, 0);
        card.SetRowSpan(chooseDirectory, 2);
        layout.Controls.Add(card, 0, 1);

        apply.Dock = DockStyle.Fill;
        apply.Margin = new Padding(0, 12, 0, 8);
        layout.Controls.Add(apply, 0, 2);
        var footer = new Panel { Dock = DockStyle.Fill, Margin = Padding.Empty };
        status.Dock = DockStyle.Fill;
        status.TextAlign = ContentAlignment.MiddleLeft;
        footer.Controls.Add(status);
        footer.Controls.Add(progress);
        layout.Controls.Add(footer, 0, 3);

        finding = ready;
        UpdateButtons();
        if (!ready) SetStatus("此版本不可用，请使用正式发布版。", Warning);
        Shown += async (_, _) => { if (ready && gamePath == null) await FindGameAsync(); };
        chooseDirectory.Click += (_, _) => ChooseGameDirectory();
        apply.Click += async (_, _) =>
        {
            if (enabled) StopGuard();
            else await EnableAsync();
        };
        guardTimer.Tick += async (_, _) => await CheckGuardAsync();
        HelpRequested += (_, e) => { e.Handled = true; ShowGuide(false); };
        trayMenu.Items.Add("打开窗口", null, (_, _) => ShowWindow());
        trayMenu.Items.Add("使用说明", null, (_, _) => ShowGuide(false));
        trayMenu.Items.Add("第三方许可", null, (_, _) => ShowGuide(true));
        trayMenu.Items.Add("退出程序", null, (_, _) =>
        {
            if (applying) { ShowWindow(); return; }
            if (gamePath != null && LocalizationJob.HasSession(gamePath, Reports))
            {
                ShowWindow();
                SetStatus("游戏退出并恢复原版后，可从托盘退出助手。", Muted);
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
        using var dialog = new Form
        {
            Text = notices ? "第三方许可" : "汉化助手使用说明",
            Icon = Icon, StartPosition = FormStartPosition.CenterScreen,
            Size = new Size(700, 540), MinimumSize = new Size(410, 300), Font = Font
        };
        string content;
        try { content = LocalizationJob.HelpText(notices); }
        catch (Exception ex) when (ex is IOException or InvalidDataException)
        {
            content = "此版本没有可读取的内置说明。请使用完整的桌面发布版。";
        }
        dialog.Controls.Add(new RichTextBox
        {
            Dock = DockStyle.Fill, ReadOnly = true, BackColor = Color.White,
            DetectUrls = false, Text = content, BorderStyle = BorderStyle.None
        });
        dialog.ShowDialog();
    }

    private static Label MakeLabel(string text, float size, FontStyle style = FontStyle.Regular) => new()
    {
        Text = text, Font = new Font("Microsoft YaHei UI", size, style), ForeColor = Ink, AutoSize = true, UseMnemonic = false
    };

    private static Button MakeButton(string text, bool primary)
    {
        var button = new Button
        {
            Text = text, AutoSize = true, FlatStyle = FlatStyle.Flat, UseVisualStyleBackColor = false,
            Margin = Padding.Empty, Padding = new Padding(10, 6, 10, 6), Cursor = Cursors.Hand,
            Font = new Font("Microsoft YaHei UI", primary ? 12 : 10, primary ? FontStyle.Bold : FontStyle.Regular)
        };
        button.FlatAppearance.BorderSize = primary ? 0 : 1;
        button.FlatAppearance.BorderColor = Color.FromArgb(209, 221, 227);
        button.FlatAppearance.MouseOverBackColor = primary ? Color.FromArgb(0, 86, 78) : Canvas;
        void Style() { button.BackColor = primary ? button.Enabled ? Accent : Color.FromArgb(221, 230, 234) : Color.White;
            button.ForeColor = primary && button.Enabled ? Color.White : Ink; }
        button.EnabledChanged += (_, _) => Style();
        Style();
        return button;
    }

    private async Task FindGameAsync()
    {
        try
        {
            var result = await Task.Run(() => GameDirectory.Detect(LoadGamePath()));
            if (IsDisposed) return;
            gamePath = result.Path;
            SetStatus(result.Multiple ? "找到多个安装，请手动选择一个。" : gamePath == null ?
                "没有自动找到游戏，请选择安装目录。" : "点击「开启汉化」后即可使用。", result.Multiple ? Warning : Muted);
        }
        catch (Exception ex)
        {
            Trace.TraceWarning("Directory detection failed: {0}", ex);
            if (!IsDisposed) SetStatus("无法自动找到游戏，请手动选择目录。", Warning);
        }
        finally
        {
            finding = false;
            if (!IsDisposed) UpdateButtons();
        }
        if (!IsDisposed && gamePath != null && LocalizationJob.HasSession(gamePath, Reports))
        {
            StartGuard();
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
            SetStatus("未找到游戏，请重新选择安装目录。", Warning);
            return;
        }
        gamePath = verified;
        SaveGamePath();
        UpdateButtons();
        SetStatus("目录已确认，关闭游戏和更新器后即可汉化。", Muted);
    }

    private async Task EnableAsync()
    {
        if (GameDirectory.Verify(gamePath) is not { } game)
        {
            gamePath = null;
            UpdateButtons();
            SetStatus("游戏目录不可用，请重新选择。", Warning);
            return;
        }
        DebugDiagnostics.Log($"ENABLE game={game}");
        applying = true;
        UpdateButtons();
        SetStatus("正在检查汉化资源…", Muted);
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
                    SetStatus("汉化已开启，守护在后台运行。", Accent);
                    return;
                }
                if (!GameSession.IsRunning("NGM64") && GameSession.IsRunning("DNFM"))
                {
                    ShowWindow();
                    if (MessageBox.Show(this, "需要先关闭游戏才能准备或应用汉化资源。确认后会尝试正常关闭；如果游戏没有退出，将强制关闭。未保存的进度可能丢失。\n\n现在关闭游戏吗？", "确认关闭游戏", MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.Yes)
                    {
                        SetStatus("未开启汉化。可以退出游戏后再试。", Muted);
                        return;
                    }
                    SetStatus("正在关闭游戏…", Muted);
                    await Task.Run(() => GameSession.CloseSelectedGameAsync(game));
                }
            }
            StartGuard();
        }
        catch (GameSession.CloseGameException ex)
        {
            DebugDiagnostics.Log($"ENABLE failed: {ex}");
            Trace.TraceWarning("Game close failed: {0}", ex);
            SetStatus(ex.Message, Warning);
        }
        catch (Exception ex) when (LocalizationWorker.IsMemoryPressure(ex))
        {
            // Verification can fail before the worker starts. Leave the client
            // alone and let the guard prepare when the directory is idle.
            StartGuard();
            retryAfter = DateTime.UtcNow.AddSeconds(10);
            SetStatus("系统暂时无法分配内存，助手会在空闲时自动重试。", Warning);
        }
        catch (Exception ex)
        {
            DebugDiagnostics.Log($"ENABLE failed: {ex}");
            Trace.TraceError("Enable failed: {0}", ex);
            SetStatus("未开启汉化。请手动关闭游戏后重试。", Warning);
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
                SetStatus("正在等待官方更新完成，不会修改游戏文件。", Muted);
                return;
            case GuardSchedule.Action.WaitForGame:
                prepared = false;
                retryAfter = DateTime.MinValue;
                UpdateButtons();
                SetStatus("本次启动已进入游戏，退出后会自动准备汉化。", Warning);
                return;
        }
        bool afterUpdater = decision == GuardSchedule.Action.RefreshAfterUpdater;
        bool beforeGame = decision == GuardSchedule.Action.RefreshBeforeGame;
        if (DateTime.UtcNow < retryAfter) return;
        applying = true;
        DebugDiagnostics.Log($"REFRESH start afterUpdater={afterUpdater} beforeGame={beforeGame} game={playing}");
        UpdateButtons();
        SetStatus("正在检查汉化资源…", Muted);
        try
        {
            IProgress<string> progress = new Progress<string>(message => SetStatus(message, Muted));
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
                    SetStatus("预备资源已失效。游戏和更新器退出后会自动重新准备。", Warning);
                }
                else
                {
                    retryAfter = DateTime.UtcNow.AddMilliseconds(750);
                    SetStatus("等待可应用的预备资源。", Muted);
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
                SetStatus("正在等待官方更新完成，不会修改游戏文件。", Muted);
                return;
            }
            string readyMessage = !beforeGame && !afterUpdater
                ? outcome.AlreadyApplied
                    ? "检测到上次留下的汉化。请正常启动一次，让更新器恢复原版以建立备份。"
                    : "汉化已准备，原版未改动。请从官方启动器正常启动游戏。"
                : gameSeen ? "已写回汉化。本局已加载的文字不会立即切换。" : ReadyMessage;
            bool missingFont = prepared && outcome.Summary.FallbackRows > 0;
            if (prepared && outcome.ImagesPending)
                readyMessage = "可启动游戏。还有图集待识别，启动后暂停，退出后自动继续。";
            if (missingFont)
                readyMessage = $"中文字体未匹配，{outcome.Summary.FallbackRows} 条城镇文字保留韩文。其他汉化可正常使用。";
            SetStatus(prepared ? readyMessage : "当前版本没有可应用的汉化。", prepared && !missingFont ? Accent : Warning);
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
                SetStatus("游戏资源暂不可替换，等待下一次检查。", Warning);
            }
            else if (GameSession.IsRunning("NGM64"))
            {
                guard.UpdaterStarted();
                retryAfter = DateTime.MinValue;
                SetStatus("正在等待官方更新完成，不会修改游戏文件。", Muted);
            }
            else if (!afterUpdater && GameSession.IsRunning("DNFM"))
            {
                SetStatus("本次启动已进入游戏，退出后会自动准备汉化。", Warning);
            }
            else if (LocalizationWorker.IsMemoryPressure(ex))
            {
                retryAfter = DateTime.UtcNow.AddSeconds(afterUpdater ? 1 : 10);
                SetStatus("系统暂时无法分配内存，将自动重试并复用已保存的进度。", Warning);
            }
            else if (ex is LocalizationJob.ImagePreparationException)
            {
                guard.Reset();
                retryAfter = DateTime.UtcNow.AddSeconds(10);
                SetStatus("图片暂未处理完，已保存进度，将自动重试。", Warning);
            }
            else if (ex is InvalidDataException)
            {
                guard.Settle(GameSession.ObserveResources(game));
                SetStatus(ex.Message.Split(['\r', '\n'], 2)[0], Warning);
            }
            else if (ex is IOException)
            {
                retryAfter = DateTime.UtcNow.AddSeconds(afterUpdater ? 1 : 10);
                SetStatus("暂时无法写入汉化文件，将自动重试。", Warning);
            }
            else
            {
                guard.Settle(GameSession.ObserveResources(game));
                SetStatus("当前版本无法应用汉化，等待游戏更新。", Warning);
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
        SetStatus("正在后台识别新图片，可随时启动游戏。", Accent);
        try
        {
            IProgress<string> progress = new Progress<string>(message =>
            {
                if (imagePass == pass && !pass.IsCancellationRequested && !IsDisposed && enabled && game == gamePath)
                    SetStatus("可启动游戏。" + message, Accent);
            });
            bool complete = await Task.Run(() => LocalizationJob.FinishImageCache(game, Reports, pass.Token, progress.Report));
            if (pass.IsCancellationRequested || IsDisposed || !enabled || game != gamePath) return;
            if (!complete)
            {
                SetStatus("图片识别进度已保存，稍后自动继续。可以启动游戏。", Accent);
                return;
            }
            if (guard.IsSettled(snapshot) && !LocalizationJob.HasSession(game, Reports) &&
                !GameSession.IsRunning("NGM64") && !GameSession.IsRunning("DNFM"))
            {
                guard.Reset(); // Replay the verified cache through the normal preparation checks.
                SetStatus("图片已处理，正在更新汉化缓存。", Accent);
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception error)
        {
            DebugDiagnostics.Log($"IMAGE idle pass deferred: {error}");
            if (!pass.IsCancellationRequested && !IsDisposed && enabled && game == gamePath)
                SetStatus("部分图片暂时无法处理，助手会自动重试。可以启动游戏。", Warning);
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
        applying = true;
        UpdateButtons();
        SetStatus("正在还原游戏原版资源…", Muted);
        try
        {
            IProgress<string> progress = new Progress<string>(message => SetStatus(message, Muted));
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
                SetStatus("游戏文件已变化，未覆盖；请重新开启汉化。", Warning);
            }
            else
            {
                prepared = preparedBuild != null && result != LocalizationJob.RestoreResult.NeedsPreparation;
                retryAfter = DateTime.MinValue;
                SetStatus(prepared ? "原版已还原。助手继续待命，下次启动游戏时自动应用。" :
                    "原版已还原，正在重新准备下次启动的汉化资源。", Accent);
                if (!prepared) guard.Reset();
            }
        }
        catch (Exception ex)
        {
            DebugDiagnostics.Log($"SESSION restore failed: {ex}");
            retryAfter = DateTime.UtcNow.AddSeconds(3);
            SetStatus("暂未还原原版脚本，将自动重试。", Warning);
        }
        finally
        {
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
            SetStatus("请等游戏退出并恢复原版后再停止守护。", Warning);
            return;
        }
        enabled = prepared = false;
        imagePass?.Cancel();
        guardTimer.Stop();
        DebugDiagnostics.Log("GUARD stopped");
        SetStatus("已停止后台守护。", Muted);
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
            directoryTip.Dispose();
        }
        base.Dispose(disposing);
        if (disposing) appIcon?.Dispose();
    }

    private void UpdateButtons()
    {
        bool hasGame = gamePath != null;
        directoryState.Text = finding ? "正在查找…" : hasGame ? gamePath : "未选择目录";
        directoryTip.SetToolTip(directoryState, hasGame ? gamePath : "");
        directoryState.ForeColor = hasGame ? Accent : Ink;
        chooseDirectory.Text = hasGame ? "更换目录…" : "选择目录…";
        chooseDirectory.Enabled = ready && !finding && !applying && !enabled;
        apply.Text = enabled ? "停止守护" : "开启汉化";
        apply.Enabled = ready && !finding && !applying && hasGame;
        mode.Text = prepared ? "已开启汉化" : enabled ? "等待就绪" : "未开启";
        mode.ForeColor = prepared ? Accent : Muted;
        tray.Visible = enabled || hiddenInTray;
        tray.Text = prepared ? "DNFM 汉化助手 · 已开启" : "DNFM 汉化助手";
        progress.Visible = finding || applying;
    }

    private void SetStatus(string message, Color color)
    {
        status.Text = message;
        status.ForeColor = color;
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
