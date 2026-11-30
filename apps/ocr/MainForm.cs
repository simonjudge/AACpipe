using System.Diagnostics;
using System.Text.RegularExpressions;

namespace AACpipe.Ocr;

internal sealed class MainForm : Form
{
    private readonly ComboBox windows = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 320 };
    private readonly TextBox language = new() { Text = "eng", Width = 80 };
    private readonly CheckBox autoShare = new() { Text = "Automatically share when the saved AAC chat area is visible", AutoSize = true, Checked = true };
    private readonly BandSelector selector = new() { Dock = DockStyle.Fill };
    private readonly TextBox preview = new() { Dock = DockStyle.Bottom, Height = 65, Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Vertical };
    private readonly Label status = new() { Dock = DockStyle.Bottom, Height = 76, Text = "Looking for the AAC window...", Padding = new Padding(5) };
    private readonly CheckBox soleSource = new() { Text = "Grid/direct content updates are disabled; OCR is the only composition source.", AutoSize = true };
    private readonly System.Windows.Forms.Timer timer = new() { Interval = 250 };
    private readonly Stopwatch clock = Stopwatch.StartNew();
    private readonly TextTracker tracker = new();
    private readonly List<Control> setupControls = [];
    private readonly Button start;
    private readonly NotifyIcon tray;
    private readonly CancellationTokenSource lifetime = new();
    private WindowTarget? target;
    private Size captureSize;
    private CaptureMode captureMode;
    private List<byte[]>? blankBands;
    private Recognizer? recognizer;
    private OcrProfile? profile;
    private bool sharing;
    private bool busy;
    private bool exiting;
    private int generation;
    private TimeSpan retryAfter;
    private TimeSpan lastProbe;
    private BridgeSnapshot? acknowledgedSnapshot;
    private readonly bool background;
    private readonly string? bridgeExecutable;
    private readonly string modelDirectory;
    private readonly IOcrWindowSource windowSource;

    internal MainForm(bool background = false, string? bridgeExecutable = null, string? modelDirectory = null,
        IOcrWindowSource? windowSource = null)
    {
        this.background = background;
        this.bridgeExecutable = bridgeExecutable;
        this.modelDirectory = modelDirectory ?? Path.Combine(AppContext.BaseDirectory, "tessdata");
        this.windowSource = windowSource ?? new OcrWindowSource();
        Text = "AACpipe OCR - local chat-area text capture";
        Size = new Size(1080, 760);
        MinimumSize = new Size(850, 620);
        var setup = new FlowLayoutPanel { Dock = DockStyle.Top, AutoSize = true, Padding = new Padding(5) };
        AddSetup(setup, windows);
        AddSetup(setup, Button("Refresh windows", RefreshWindows));
        AddSetup(setup, Button("Capture", CaptureSelection));
        AddSetup(setup, Button("Clear chat area", () => selector.ClearBands()));
        AddSetup(setup, new Label { Text = "Language:", AutoSize = true, Padding = new Padding(0, 7, 0, 0) });
        AddSetup(setup, language);
        AddSetup(setup, Button("Calibrate EMPTY text", Calibrate));
        var preferences = new FlowLayoutPanel { Dock = DockStyle.Top, AutoSize = true, Padding = new Padding(5) };
        AddSetup(preferences, autoShare);
        AddSetup(preferences, soleSource);
        var controls = new FlowLayoutPanel { Dock = DockStyle.Top, AutoSize = true, Padding = new Padding(5) };
        start = Button("Start / resume sharing", StartSharing);
        controls.Controls.Add(start);
        controls.Controls.Add(Button("Pause (keep text)", () => Pause("Paused. The partner still sees the last shared text. Use Stop and clear to remove it.")));
        controls.Controls.Add(Button("Stop and clear", StopAndClear));
        controls.Controls.Add(Button("Quit", Quit));
        var help = new Label
        {
            Dock = DockStyle.Top,
            Height = 76,
            Padding = new Padding(5),
            Text = "1. The AAC window and its chat area are found automatically (green box); if wrong, pick the window and click Capture,\n" +
                "or drag ONE rectangle around the whole chat area (symbols and all lines; symbols are ignored).  " +
                "2. Clear the AAC message and calibrate EMPTY text once.  3. Confirm OCR is the only source and enable sharing. Settings are saved automatically. " +
                "Do not resize/reflow the AAC layout. Closing this window leaves OCR in the tray."
        };
        Controls.Add(selector);
        Controls.Add(preview);
        Controls.Add(status);
        Controls.Add(help);
        Controls.Add(controls);
        Controls.Add(preferences);
        Controls.Add(setup);
        selector.BandsChanged += () =>
        {
            blankBands = null;
            status.Text = $"{selector.Bands.Count} chat area(s) selected. Calibrate with an empty AAC message.";
            if (selector.Bands.Count == 0 && profile is not null)
            {
                profile = profile with { BackgroundColours = null, AutoShare = false };
                try { profile.Save(); }
                catch (Exception error) { Report(error); }
            }
            TrySaveSettings();
        };
        autoShare.CheckedChanged += (_, _) => PreferencesChanged();
        soleSource.CheckedChanged += (_, _) => PreferencesChanged();
        language.Validated += (_, _) => TrySaveSettings();
        timer.Tick += async (_, _) => await Tick();
        windows.SelectionChangeCommitted += async (_, _) =>
        {
            try { await CaptureSelection(); }
            catch (Exception error) { Report(error); }
        };
        Shown += async (_, _) =>
        {
            if (RestoreSavedSetup())
            {
                if (background || sharing) Hide();
                return;
            }
            if (background)
            {
                Hide();
                status.Text = "Open OCR setup from AACpipe to select and calibrate the AAC chat area.";
                return;
            }
            if (windows.SelectedItem is null)
            {
                status.Text = "No AAC application found. Start it, click Refresh windows, choose its window and click Capture.";
                return;
            }
            try { await CaptureSelection(); }
            catch (Exception error) { Report(error); }
        };
        var menu = new ContextMenuStrip();
        menu.Items.Add("Show setup", null, (_, _) => { Show(); WindowState = FormWindowState.Normal; Activate(); });
        menu.Items.Add("Pause (keep text)", null, (_, _) => Pause("Paused from tray. Last shared text remains on the partner display."));
        menu.Items.Add("Stop and clear", null, async (_, _) => await StopAndClear());
        menu.Items.Add("Quit", null, async (_, _) => await Quit());
        tray = new NotifyIcon { Icon = SystemIcons.Application, Text = "AACpipe OCR: paused", Visible = true, ContextMenuStrip = menu };
        tray.DoubleClick += (_, _) => { Show(); WindowState = FormWindowState.Normal; Activate(); };
        FormClosing += (_, e) =>
        {
            if (exiting) return;
            e.Cancel = true;
            Hide();
        };
        FormClosed += (_, _) =>
        {
            lifetime.Cancel();
            timer.Dispose();
            tray.Dispose();
            if (!busy) recognizer?.Dispose();
        };
        try
        {
            profile = OcrProfile.Load();
            if (profile is not null)
            {
                language.Text = profile.Language;
                autoShare.Checked = profile.AutoShare;
                soleSource.Checked = profile.SoleSource;
            }
            RefreshWindows();
        }
        catch (Exception error) { Report(error); }
    }

    private void AddSetup(FlowLayoutPanel panel, Control control)
    {
        panel.Controls.Add(control);
        setupControls.Add(control);
    }

    private Button Button(string text, Action action) => Button(text, () => { action(); return Task.CompletedTask; });

    private Button Button(string text, Func<Task> action)
    {
        var button = new Button { Text = text, AutoSize = true };
        button.Click += async (_, _) =>
        {
            try { await action(); }
            catch (Exception error) { Report(error); }
        };
        return button;
    }

    private void RefreshWindows()
    {
        var list = windowSource.ListWindows();
        windows.DataSource = list;
        var guess = ChatAreaFinder.GuessWindow(list, profile?.ProcessName);
        if (guess is not null) windows.SelectedItem = guess;
        else windows.SelectedIndex = -1;
    }

    private bool RestoreSavedSetup()
    {
        if (profile is null) return false;
        var savedBlank = profile.RestoreBlank();
        if (savedBlank is null) return false;
        captureSize = new Size(profile.Width, profile.Height);
        selector.SetBands(profile.Bands);
        blankBands = savedBlank;
        target = windowSource.FindSaved(profile);
        captureMode = CaptureMode.Screen;
        status.Text = "Saved capture settings restored. Waiting for the AAC chat area to be visible.";
        if (profile.AutoShare && profile.SoleSource)
        {
            try { StartSharing(); }
            catch (Exception error) { Report(error); }
        }
        return true;
    }

    private async Task CaptureSelection()
    {
        if (busy) throw new InvalidOperationException("Wait for the current capture to finish.");
        target = windows.SelectedItem as WindowTarget ?? throw new InvalidOperationException("Select the AAC window first.");
        blankBands = null;
        selector.ClearBands();
        var (frame, mode) = await CaptureForSetup(target);
        captureMode = mode;
        captureSize = frame.Size;
        selector.SetImage(frame);
        using var process = Process.GetProcessById((int)target.ProcessId);
        string found;
        if (profile is not null && profile.ProcessName == process.ProcessName &&
            profile.Width == frame.Width && profile.Height == frame.Height)
        {
            selector.SetBands(profile.Bands);
            found = "Chat area restored from the saved profile (green box). If it is wrong, drag a new rectangle. ";
        }
        else if (ChatAreaFinder.FindChatArea(frame) is { } area)
        {
            selector.SetBands([area]);
            found = "Chat area found automatically (green box). If it is wrong, drag a new rectangle around the whole chat area. ";
        }
        else found = "Drag one rectangle around the whole chat area, including symbols and all lines. ";
        status.Text = $"Captured {target.Title}. " + found + (captureMode == CaptureMode.Screen
            ? "This application does not support background capture, so the visible screen is read: keep the chat area uncovered while sharing. "
            : "") + "Then clear the AAC message and click Calibrate EMPTY text.";
        TrySaveSettings();
    }

    private async Task Calibrate()
    {
        var selected = target ?? throw new InvalidOperationException("Capture the AAC window first.");
        if (selector.Bands.Count == 0) throw new InvalidOperationException("Drag a rectangle around the chat area first.");
        if (MessageBox.Show(this, "Is the AAC message EMPTY, with no text, symbols or placeholder inside the selected chat area?\n" +
            "The current image of the chat area becomes the blank reference.",
            "Confirm empty message", MessageBoxButtons.YesNo, MessageBoxIcon.Warning) != DialogResult.Yes) return;
        var (frame, mode) = await CaptureForSetup(selected, captureSize);
        using var reference = frame;
        captureMode = mode;
        blankBands = Recognizer.Calibrate(frame, selector.Bands);
        SaveSettings();
        status.Text = profile?.BackgroundColours is null
            ? "Calibrated. This patterned background needs calibration after restart; capture geometry is saved."
            : "Calibrated and saved. Confirm OCR is the only source, then start sharing. Future sessions start automatically.";
        if (autoShare.Checked && soleSource.Checked) StartSharing();
    }

    private async Task<(Bitmap Frame, CaptureMode Mode)> CaptureForSetup(WindowTarget selected, Size? size = null)
    {
        busy = true;
        UpdateControls();
        var mode = captureMode;
        var regions = selector.Bands.ToArray();
        // While this window is still in front, Windows allows it to bring the AAC window forward.
        WindowCapture.BringToFront(selected);
        // A screen capture would otherwise photograph this window if it overlaps the AAC application.
        var wasVisible = Visible && WindowState != FormWindowState.Minimized;
        if (wasVisible)
        {
            Hide();
            await Task.Delay(400);
        }
        var capture = Task.Run(() => size is { } known
            ? WindowCapture.Capture(selected, mode, known, regions)
            : WindowCapture.CaptureForSetup(selected));
        try { return await capture.WaitAsync(TimeSpan.FromSeconds(3)); }
        catch
        {
            // PrintWindow can block inside another application. Do not allow overlapping captures.
            status.Text = "Capture did not complete. Waiting for the selected application; no text is being sent.";
            try { using var abandoned = (await capture).Item1; }
            catch (Exception error) { Report(error); }
            throw;
        }
        finally
        {
            if (wasVisible && !IsDisposed)
            {
                Show();
                // The AAC window was brought forward for the capture; return above it so the result can be checked.
                // Windows may refuse to give this window the focus, but a brief topmost flag still raises it.
                TopMost = true;
                TopMost = false;
                Activate();
            }
            busy = false;
            if (!IsDisposed) UpdateControls();
        }
    }

    private void TrySaveSettings()
    {
        if (busy || sharing || target is null || selector.Bands.Count == 0) return;
        try { SaveSettings(); }
        catch (Exception error) { Report(error); }
    }

    private void PreferencesChanged()
    {
        TrySaveSettings();
        if (sharing || busy || blankBands is null || !autoShare.Checked || !soleSource.Checked) return;
        try { StartSharing(); }
        catch (Exception error) { Report(error); }
    }

    private void SaveSettings()
    {
        var selected = target ?? throw new InvalidOperationException("Capture the AAC window first.");
        if (selector.Bands.Count == 0) throw new InvalidOperationException("Select the chat area first.");
        if (!Regex.IsMatch(language.Text, @"^[a-zA-Z0-9_]+(?:\+[a-zA-Z0-9_]+)*$"))
            throw new InvalidOperationException("Use a Tesseract language name, for example eng or eng+fra.");
        using var process = Process.GetProcessById((int)selected.ProcessId);
        profile = new OcrProfile(process.ProcessName, captureSize.Width, captureSize.Height,
            selector.Bands.ToArray(), language.Text.Trim(), selected.Title,
            blankBands is null ? null : OcrProfile.RememberBackground(blankBands, selector.Bands),
            autoShare.Checked, soleSource.Checked);
        profile.Save();
    }

    private void StartSharing()
    {
        if (sharing) return;
        if (busy) throw new InvalidOperationException("Wait for the current capture or bridge command to finish.");
        if (blankBands is null) throw new InvalidOperationException("Capture, select the chat area and calibrate EMPTY text first.");
        if (!soleSource.Checked)
        {
            soleSource.Focus();
            throw new InvalidOperationException("Tick \"OCR is the only composition source\" to confirm Grid is not also sending text to AACpipe, then start again.");
        }
        _ = CreateBridge();
        if (!Regex.IsMatch(language.Text, @"^[a-zA-Z0-9_]+(?:\+[a-zA-Z0-9_]+)*$"))
            throw new InvalidOperationException("Use a Tesseract language name, for example eng or eng+fra.");
        recognizer?.Dispose();
        recognizer = null;
        recognizer = new Recognizer(modelDirectory, language.Text);
        if (target is not null) SaveSettings();
        tracker.Resynchronize();
        selector.SetImage(null);
        preview.Text = "";
        sharing = true;
        generation++;
        retryAfter = TimeSpan.Zero;
        lastProbe = TimeSpan.MinValue;
        acknowledgedSnapshot = null;
        status.Text = "Sharing enabled. OCR may make mistakes. No speech events will be inferred.";
        // Screen capture reads visible pixels, so keep this window from covering the chat area.
        if (captureMode == CaptureMode.Screen) WindowState = FormWindowState.Minimized;
        tray.Text = "AACpipe OCR: sharing";
        UpdateControls();
        timer.Start();
    }

    private void Pause(string message)
    {
        sharing = false;
        generation++;
        timer.Stop();
        tracker.Invalidate();
        status.Text = message;
        tray.Text = "AACpipe OCR: paused";
        UpdateControls();
    }

    private async Task StopAndClear()
    {
        Pause("Stopping OCR...");
        if (busy) throw new InvalidOperationException("OCR is paused. Wait for the in-flight operation, then press Stop and clear again.");
        busy = true;
        UpdateControls();
        try
        {
            await CreateBridge().SendAsync("", lifetime.Token);
            tracker.Resynchronize();
            preview.Text = "";
            status.Text = "Stopped. The partner display was cleared.";
        }
        finally { busy = false; UpdateControls(); }
    }

    private async Task Tick()
    {
        if (!sharing || busy || clock.Elapsed < retryAfter) return;
        busy = true;
        UpdateControls();
        var session = generation;
        var selected = target;
        var savedProfile = profile;
        var reader = recognizer!;
        var bands = selector.Bands.ToArray();
        var blanks = blankBands!;
        var mode = captureMode;
        var work = Task.Run(() =>
        {
            if (selected is null || !windowSource.IsAvailable(selected))
                selected = savedProfile is null ? null : windowSource.FindSaved(savedProfile);
            if (selected is null) throw new InvalidOperationException("Waiting for the saved AAC window. No text is being sent.");
            windowSource.RequireVisible(selected, captureSize, bands);
            var (frame, used) = windowSource.Capture(selected, mode, captureSize, bands);
            using (frame) return (Text: reader.Read(frame, bands, blanks), Mode: used, Selected: selected);
        });
        try
        {
            var (text, used, source) = await work.WaitAsync(TimeSpan.FromSeconds(3), lifetime.Token);
            target = source;
            if (used != captureMode)
            {
                // The app stopped providing window captures; screen capture needs this window out of the way.
                captureMode = used;
                WindowState = FormWindowState.Minimized;
            }
            if (!sharing || session != generation) return;
            if (lastProbe == TimeSpan.MinValue || clock.Elapsed - lastProbe >= TimeSpan.FromSeconds(2))
            {
                var snapshot = await CreateBridge().ProbeAsync(lifetime.Token);
                if (!sharing || session != generation) return;
                lastProbe = clock.Elapsed;
                if (acknowledgedSnapshot is not null && snapshot != acknowledgedSnapshot)
                {
                    Pause("AACpipe's composition changed or restarted. Disable competing sources and resume to resynchronise. Nothing was overwritten.");
                    return;
                }
            }
            preview.Text = text;
            var update = tracker.Observe(text, clock.Elapsed);
            if (update is null) return;
            try
            {
                // Bridge probing may take time; do not send a frame after its source has become covered.
                windowSource.RequireVisible(source, captureSize, bands);
                acknowledgedSnapshot = await CreateBridge().SendAsync(update, lifetime.Token);
            }
            catch
            {
                tracker.Resynchronize();
                throw;
            }
            tracker.Acknowledge(update);
            status.Text = "Sharing: latest stable text acknowledged by AACpipe. Graphic symbols are not sent.";
        }
        catch (OperationCanceledException) when (exiting) { }
        catch (Exception error)
        {
            tracker.Invalidate();
            retryAfter = clock.Elapsed + TimeSpan.FromSeconds(2);
            if (!autoShare.Checked && (error is IOException or TimeoutException))
                Pause("Sharing paused: " + error.Message + " Last shared text remains visible. Resume to resynchronise.");
            else
            {
                status.Text = "Not sending: " + error.Message + " Last shared text remains visible.";
                tray.Text = "AACpipe OCR: check capture";
            }
        }
        finally
        {
            if (!work.IsCompleted)
            {
                try { await work; }
                catch (Exception error) { if (!exiting) Report(error); }
            }
            busy = false;
            if (exiting) reader.Dispose();
            else if (!IsDisposed) UpdateControls();
        }
    }

    private async Task Quit()
    {
        var choice = MessageBox.Show(this, "Clear the partner display before quitting?\nYes: stop and clear. No: leave the last shared text. Cancel: keep OCR open.",
            "Quit AACpipe OCR", MessageBoxButtons.YesNoCancel, MessageBoxIcon.Question);
        if (choice == DialogResult.Cancel) return;
        if (choice == DialogResult.Yes) await StopAndClear();
        Pause("Stopped.");
        exiting = true;
        Close();
    }

    internal void ShowSetup()
    {
        Show();
        WindowState = FormWindowState.Normal;
        Activate();
    }

    private BridgeClient CreateBridge() => new(bridgeExecutable ?? BridgeClient.FindExecutable());

    internal void Shutdown()
    {
        Pause("Stopped by AACpipe.");
        exiting = true;
        Close();
    }

    private void UpdateControls()
    {
        foreach (var control in setupControls) control.Enabled = !sharing && !busy;
        selector.Enabled = !sharing && !busy;
        start.Enabled = !sharing && !busy;
    }

    private void Report(Exception error)
    {
        if (exiting) return;
        status.Text = "Error: " + error.Message;
        tray.Text = "AACpipe OCR: action needed";
    }
}
