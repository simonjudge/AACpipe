using System.Diagnostics;
using System.Drawing;
using System.Text;
using System.Text.Json;
using System.Windows.Forms;
using AACpipe.Ocr;

internal static class Program
{
    private static int passed;

    [STAThread]
    private static int Main(string[] args)
    {
        // The same executable is a deterministic child-process bridge fixture.
        if (args.Contains("--json")) return FakeBridge(args);
        // Match the app (PerMonitorV2) so window and screen coordinates are both physical pixels.
        Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
        try
        {
            TestTracker();
            TestBridgeParsing();
            TestBridgeTransport().GetAwaiter().GetResult();
            var modelPath = args.Length > 0 ? Path.GetFullPath(args[0]) : throw new ArgumentException("Pass the tessdata directory.");
            TestLayout();
            TestChatAreaFinder();
            TestProfile();
            TestRecognition(modelPath);
            Exception? uiError = null;
            using var context = new ApplicationContext();
            void RunUiTests(object? sender, EventArgs e)
            {
                Application.Idle -= RunUiTests;
                try
                {
                    Console.WriteLine("  checking three-step setup");
                    TestSetup(modelPath);
                    Console.WriteLine("  checking isolated automatic sharing");
                    TestAutomaticSharing(modelPath);
                    if (!args.Contains("--no-desktop"))
                    {
                        Console.WriteLine("  checking window capture");
                        TestWindowCapture();
                        Console.WriteLine("  checking companion commands");
                        TestCompanionCommands();
                    }
                    else Console.WriteLine("SKIP: desktop capture/lifecycle tests (--no-desktop).");
                }
                catch (Exception error) { uiError = error; }
                finally { context.ExitThread(); }
            }
            Application.Idle += RunUiTests;
            Application.Run(context);
            if (uiError is not null) throw new InvalidOperationException("UI fixture failed.", uiError);
            Console.WriteLine($"PASS: {passed} assertions.");
            return 0;
        }
        catch (Exception error)
        {
            Console.Error.WriteLine(error);
            return 1;
        }
    }

    private static void Check(bool result, string name)
    {
        if (!result) throw new InvalidOperationException("FAIL: " + name);
        passed++;
    }

    private static void Throws<T>(Action action, string name) where T : Exception
    {
        try { action(); }
        catch (T) { passed++; return; }
        throw new InvalidOperationException("FAIL: " + name);
    }

    private static void TestTracker()
    {
        var tracker = new TextTracker();
        Check(tracker.Observe("Hello", TimeSpan.Zero) is null, "first observation is not published");
        Check(tracker.Observe("Hello", TimeSpan.FromMilliseconds(250)) == "Hello", "two matching observations publish");
        tracker.Acknowledge("Hello");
        for (var i = 2; i < 100; i++)
            Check(tracker.Observe("Hello", TimeSpan.FromMilliseconds(i * 250)) is null, "identical text sends nothing");
        Check(tracker.Observe("Hell", TimeSpan.FromSeconds(25)) is null, "deletion needs confirmation");
        Check(tracker.Observe("Hell", TimeSpan.FromSeconds(25.25)) == "Hell", "confirmed deletion replaces text");
        tracker.Acknowledge("Hell");
        Check(tracker.Observe("", TimeSpan.FromSeconds(26)) is null, "blank is not immediately cleared");
        Check(tracker.Observe("", TimeSpan.FromSeconds(26.25)) is null, "blank needs longer confirmation");
        Check(tracker.Observe("", TimeSpan.FromSeconds(26.75)) == "", "blank clears at 750ms");
        tracker.Invalidate();
        Check(tracker.Observe("", TimeSpan.FromSeconds(27)) is null, "failure resets blank confirmation");
        tracker.Acknowledge("Again");
        tracker.Resynchronize();
        Check(tracker.Observe("Again", TimeSpan.FromSeconds(30)) is null, "resume reobserves");
        Check(tracker.Observe("Again", TimeSpan.FromSeconds(30.25)) == "Again", "resume republishes identical current text");
        tracker.Invalidate();
        tracker.Observe("Slow", TimeSpan.FromSeconds(40));
        Check(tracker.Observe("Slow", TimeSpan.FromSeconds(42)) is null, "long observation gap resets evidence");
        Check(TextTracker.Normalize("  Hello\n  partner\t ") == "Hello partner", "normalise like Publisher");
        Throws<InvalidOperationException>(() => tracker.Observe(new string('a', 4097), TimeSpan.Zero), "byte limit");
        Throws<InvalidOperationException>(() => tracker.Observe(new string('\u65e5', 1366), TimeSpan.Zero), "UTF-8 byte limit");
    }

    private static void TestBridgeParsing()
    {
        Check(BridgeClient.ParseSnapshot("""{"v":1,"ok":true,"state":"IDLE","revision":"0"}""") == new BridgeSnapshot("IDLE", "0"), "parse snapshot");
        foreach (var json in new[]
        {
            "{}", "not JSON", """{"v":1,"ok":false}""",
            """{"v":1,"ok":true,"state":"OTHER","revision":"0"}""",
            """{"v":1,"ok":true,"state":"IDLE","revision":"01"}""",
            """{"v":1,"ok":true,"state":"IDLE","revision":"18446744073709551616"}""",
            """{"v":1,"ok":true,"state":"IDLE","revision":"0","source":"other"}"""
        }) Throws<IOException>(() => BridgeClient.ParseSnapshot(json), "reject invalid bridge snapshot");
    }

    private static async Task TestBridgeTransport()
    {
        var path = Environment.ProcessPath ?? throw new InvalidOperationException("Missing test executable path.");
        var bridge = new BridgeClient(path);
        var sentence = "Quotes \"hello\" \u65e5\u672c\u8a9e\nnew line";
        var snapshot = await bridge.SendAsync(sentence, CancellationToken.None);
        Check(snapshot.Revision == Encoding.UTF8.GetByteCount(sentence).ToString(), "stdin preserves Unicode, quotes, newlines and has no BOM");
        Check((await bridge.SendAsync("", CancellationToken.None)).State == "IDLE", "blank sends clear");
        Check((await bridge.ProbeAsync(CancellationToken.None)).Revision == "42", "status probe");
        try
        {
            await bridge.SendAsync("REFUSE", CancellationToken.None);
            throw new InvalidOperationException("Bridge refusal was ignored.");
        }
        catch (IOException) { passed++; }
        using var cancel = new CancellationTokenSource(TimeSpan.FromMilliseconds(150));
        try
        {
            await bridge.SendAsync("WAIT", cancel.Token);
            throw new InvalidOperationException("Bridge cancellation was ignored.");
        }
        catch (OperationCanceledException) { passed++; }
    }

    private static int FakeBridge(string[] args)
    {
        if (!args.Contains("--preserve-window") || !args.Contains("--no-autostart")) return 2;
        var sourceIndex = Array.IndexOf(args, "--source");
        if (sourceIndex < 0 || sourceIndex + 1 >= args.Length || args[sourceIndex + 1] != "ocr") return 2;
        var text = new StreamReader(Console.OpenStandardInput(), new UTF8Encoding(false, true), detectEncodingFromByteOrderMarks: false).ReadToEnd();
        if (text == "REFUSE") return 6;
        if (text == "WAIT") Thread.Sleep(10000);
        var status = args.Contains("--status");
        var clear = args.Contains("--clear");
        if (!clear && !status && !args.Contains("--text-stdin")) return 2;
        if (args.Contains("--speak") || args.Contains("--text")) return 2;
        var log = Environment.GetEnvironmentVariable("AACPIPE_TEST_BRIDGE_LOG");
        if (log is not null)
            File.AppendAllText(log, JsonSerializer.Serialize(new { status, clear, text }) + "\n");
        Console.WriteLine(JsonSerializer.Serialize(new
        {
            v = 1,
            ok = true,
            state = clear || (status && log is null) ? "IDLE" : "COMPOSING",
            revision = status || log is not null ? "42" : Encoding.UTF8.GetByteCount(text).ToString(),
            source = Environment.GetEnvironmentVariable("AACPIPE_TEST_BRIDGE_SOURCE") is { } source
                ? source == "missing" ? null : source
                : "ocr"
        }, new JsonSerializerOptions { DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull }));
        return 0;
    }

    private static void TestLayout()
    {
        // "Hi you": letters 16 px tall; letter gaps 2 px, word gap 8 px. A 60 px picture sits above.
        Rectangle[] letters = [new(10, 100, 10, 16), new(22, 100, 4, 16), new(34, 104, 9, 12), new(45, 104, 9, 12), new(56, 104, 9, 12)];
        var picture = new Rectangle(10, 20, 60, 60);
        var (lines, letterHeight) = Recognizer.TextLines([.. letters, picture]);
        Check(lines.Count == 1 && lines[0].Top == 100 && lines[0].Bottom == 116, "one text line is found below the picture");
        Check(letterHeight is >= 12 and <= 16, $"letter height comes from the letters (actual: {letterHeight})");
        var words = Recognizer.SegmentWords(lines, letters, letterHeight);
        Check(words.Count == 1 && words[0].Count == 2 && words[0][0].Right == 26 && words[0][1].Left == 34, "letters are grouped into words by gap");
        Check(Recognizer.TextLines([new Rectangle(10, 10, 3, 16)]).Lines.Count == 0, "a single shape is not a text line");

        Rectangle[] twoRows = [new(10, 10, 9, 12), new(21, 10, 9, 12), new(10, 60, 9, 12), new(21, 60, 9, 12)];
        var (rows, rowHeight) = Recognizer.TextLines(twoRows);
        Check(rows.Count == 2, "two text rows are separate lines");
        var rowWords = Recognizer.SegmentWords(rows, twoRows, rowHeight);
        Check(rowWords.Count == 2 && rowWords[0][0].Top == 10 && rowWords[1][0].Top == 60, "lines are ordered top to bottom");

        Check(Recognizer.IsStroke(new Rectangle(0, 0, 3, 16), 12), "a plain upright stroke is a lone I");
        Check(!Recognizer.IsStroke(new Rectangle(0, 0, 9, 16), 12), "a wide letter is not a stroke");
        Check(!Recognizer.IsStroke(new Rectangle(0, 0, 2, 5), 12), "a short tick is not a stroke");

        // A detached symbol fragment near, but not on, the text line is erased; letters on the line are kept.
        using var image = new Bitmap(120, 140);
        using (var graphics = Graphics.FromImage(image))
        {
            graphics.Clear(Color.White);
            using var stroke = new Pen(Color.Black, 2) { Alignment = System.Drawing.Drawing2D.PenAlignment.Inset };
            foreach (var letter in letters) graphics.DrawRectangle(stroke, letter);
            graphics.FillEllipse(Brushes.SteelBlue, 10, 20, 60, 60);
            graphics.FillRectangle(Brushes.Black, 80, 40, 6, 6);
        }
        using var blank = new Bitmap(120, 140);
        using (var graphics = Graphics.FromImage(blank)) graphics.Clear(Color.White);
        var (cleaned, layout) = Recognizer.Analyse(Recognizer.Pixels(image), Recognizer.Pixels(blank), 120, 140);
        Check(layout.Marks.Count == letters.Length, $"only letters remain as marks (actual: {layout.Marks.Count})");
        static bool White(byte[] pixels, int x, int y) => pixels[(y * 120 + x) * 4] > 200 && pixels[(y * 120 + x) * 4 + 1] > 200;
        Check(White(cleaned, 40, 50) && White(cleaned, 82, 42), "the picture and its detached fragment are erased");
        Check(!White(cleaned, 10, 108), "letters are kept");
        Check(Recognizer.Background(Recognizer.Pixels(blank)).ToArgb() == Color.White.ToArgb(), "background is the blank's main colour");
    }
    private static void TestChatAreaFinder()
    {
        Check(ChatAreaFinder.Score("Grid 3", "Grid 3 - Voco Chat - 00 Start", null) > ChatAreaFinder.Score("explorer", "Grid layouts", null),
            "Grid 3 is preferred over a window that only mentions grids");
        Check(ChatAreaFinder.Score("notepad", "Untitled - Notepad", null) == 0, "ordinary applications are not guessed");
        Check(ChatAreaFinder.Score("MyAac", "Talker", "MyAac") > ChatAreaFinder.Score("Grid 3", "Grid 3", "MyAac"), "the saved profile's application wins");

        // A Grid-like window: a bordered chat bar across the top (with a symbol and a word in it) and coloured cells below.
        using var window = new Bitmap(1200, 700);
        using (var graphics = Graphics.FromImage(window))
        {
            graphics.Clear(Color.White);
            graphics.FillRectangle(Brushes.SlateGray, 10, 40, 250, 150);
            using var border = new Pen(Color.DarkGray, 2);
            graphics.DrawRectangle(border, 270, 40, 920, 150);
            DrawSymbol(graphics, 3, 290, 50);
            using var font = new Font("Arial", 28, FontStyle.Regular, GraphicsUnit.Pixel);
            graphics.DrawString("hello", font, Brushes.Black, 285, 125);
            for (var row = 0; row < 3; row++)
                for (var col = 0; col < 5; col++)
                {
                    graphics.FillRectangle(Brushes.LightGreen, 10 + col * 238, 205 + row * 165, 228, 155);
                    DrawSymbol(graphics, row + col, 90 + col * 238, 260 + row * 165);
                }
        }
        var found = ChatAreaFinder.FindChatArea(window);
        Check(found is { } area && Rectangle.FromLTRB(270, 40, 1192, 192).Contains(area) && area.Width > 880 && area.Height > 120,
            $"the chat bar at the top is found inside its border (actual: {found})");

        // A bar with a coloured fill and no border, touching the window edges.
        using var filled = new Bitmap(800, 500);
        using (var graphics = Graphics.FromImage(filled))
        {
            graphics.Clear(Color.FromArgb(240, 240, 240));
            using var fill = new SolidBrush(Color.FromArgb(255, 244, 200));
            graphics.FillRectangle(fill, 0, 30, 800, 90);
            graphics.FillRectangle(Brushes.SteelBlue, 20, 150, 200, 150);
        }
        var bar = ChatAreaFinder.FindChatArea(filled);
        Check(bar is { } b && b.Top >= 30 && b.Bottom <= 120 && b.Width > 750, $"a borderless filled bar is found (actual: {bar})");

        using var plain = new Bitmap(800, 500);
        using (var graphics = Graphics.FromImage(plain)) graphics.Clear(Color.White);
        Check(ChatAreaFinder.FindChatArea(plain) is null, "no chat area is guessed on an empty window");
    }
    // Original geometric pictures, not third-party symbol artwork.
    private static void DrawSymbol(Graphics graphics, int kind, int x, int y)
    {
        using var pen = new Pen(Color.Black, 4);
        switch (kind % 6)
        {
            case 0: graphics.FillEllipse(Brushes.Gold, x, y, 64, 64); graphics.DrawEllipse(pen, x, y, 64, 64); break;
            case 1: graphics.FillRectangle(Brushes.SteelBlue, x + 4, y + 4, 56, 56); break;
            case 2: graphics.FillPolygon(Brushes.Green, new Point[] {new Point(x + 32, y), new Point(x + 64, y + 64), new Point(x, y + 64) }); break;
            case 3:
                graphics.DrawEllipse(pen, x + 22, y, 20, 20);
                graphics.DrawLine(pen, x + 32, y + 20, x + 32, y + 46);
                graphics.DrawLine(pen, x + 10, y + 30, x + 54, y + 30);
                graphics.DrawLine(pen, x + 32, y + 46, x + 14, y + 64);
                graphics.DrawLine(pen, x + 32, y + 46, x + 50, y + 64);
                break;
            case 4:
                graphics.FillPolygon(Brushes.IndianRed, new Point[] {new Point(x + 32, y), new Point(x + 64, y + 28), new Point(x, y + 28) });
                graphics.FillRectangle(Brushes.Peru, x + 8, y + 28, 48, 36);
                graphics.FillRectangle(Brushes.White, x + 26, y + 42, 12, 22);
                break;
            default:
                graphics.DrawArc(pen, x + 4, y + 4, 56, 56, 200, 300);
                graphics.DrawLine(pen, x + 32, y + 10, x + 32, y + 54);
                break;
        }
    }

    private static Bitmap ChatBar(Size size, IReadOnlyList<string[]> lines)
    {
        var image = new Bitmap(size.Width, size.Height);
        using var graphics = Graphics.FromImage(image);
        graphics.Clear(Color.White);
        graphics.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;
        using var font = new Font("Arial", 22, FontStyle.Regular, GraphicsUnit.Pixel);
        var kind = 0;
        for (var row = 0; row < lines.Count; row++)
        {
            var x = 30;
            foreach (var word in lines[row])
            {
                var width = Math.Max(72, (int)graphics.MeasureString(word, font).Width + 8);
                var top = 20 + row * 125;
                DrawSymbol(graphics, kind++, x + (width - 64) / 2, top);
                var label = (int)graphics.MeasureString(word, font).Width;
                graphics.DrawString(word, font, Brushes.Black, x + (width - label) / 2, top + 72);
                x += width + 14;
            }
        }
        return image;
    }

    private static void TestRecognition(string modelPath)
    {
        var size = new Size(1000, 300);
        using var empty = ChatBar(size, []);
        // The user drags one rectangle around the whole chat area, symbols and all lines included.
        var area = new[] { new Rectangle(10, 5, 980, 285) };
        var blanks = Recognizer.Calibrate(empty, area);
        using var recognizer = new Recognizer(modelPath, "eng");
        Check(recognizer.Read(empty, area, blanks) == "", "calibrated blank is empty");

        using var frame = ChatBar(size, [["Hello", "partner", "I", "want"], ["a", "drink", "please"]]);
        var timer = Stopwatch.StartNew();
        var recognised = recognizer.Read(frame, area, blanks);
        Console.WriteLine($"  chat bar read as: \"{recognised}\" in {timer.ElapsedMilliseconds} ms");
        Check(recognised == "Hello partner I want a drink please", $"symbols are ignored and both lines read in order (actual: {recognised})");

        using (var graphics = Graphics.FromImage(frame)) graphics.FillRectangle(Brushes.Black, 282, 222, 2, 26);
        var withCursor = recognizer.Read(frame, area, blanks);
        Check(withCursor == "Hello partner I want a drink please", $"a text cursor after the last word is not read as I (actual: {withCursor})");
        Check(Recognizer.IsCursor(new Rectangle(270, 213, 2, 26), [new Rectangle(201, 216, 61, 20), new Rectangle(270, 213, 2, 26)]), "trailing thin stroke is a cursor");
        Check(!Recognizer.IsCursor(new Rectangle(242, 91, 2, 16), [new Rectangle(242, 91, 2, 16), new Rectangle(305, 91, 44, 16)]), "a lone I followed by more text is not a cursor");
        Check(!Recognizer.IsCursor(new Rectangle(242, 91, 2, 16), [new Rectangle(242, 91, 2, 16), new Rectangle(51, 220, 10, 12)]), "a lone I above another text row is not a cursor");

        using var single = ChatBar(size, [["Hello"]]);
        Check(recognizer.Read(single, area, blanks) == "Hello", "a single symbol word");

        using var symbolsOnly = (Bitmap)empty.Clone();
        using (var graphics = Graphics.FromImage(symbolsOnly))
            for (var kind = 0; kind < 6; kind++) DrawSymbol(graphics, kind, 30 + kind * 90, 20);
        try { Console.WriteLine("  symbols-only read as: \"" + recognizer.Read(symbolsOnly, area, blanks) + "\""); } catch (InvalidOperationException) { }
        Throws<InvalidOperationException>(() => recognizer.Read(symbolsOnly, area, blanks), "symbols without readable text never clear the partner display");

        using var cursor = (Bitmap)empty.Clone();
        using (var graphics = Graphics.FromImage(cursor)) graphics.FillRectangle(Brushes.Black, 30, 100, 2, 26);
        Check(recognizer.Read(cursor, area, blanks) == "", "a blinking text cursor alone is blank");

        using var failed = new Bitmap(size.Width, size.Height);
        using (var graphics = Graphics.FromImage(failed)) graphics.Clear(Color.Black);
        Throws<InvalidOperationException>(() => recognizer.Read(failed, area, blanks), "black failed capture is not clear");
        var changed = blanks[0].ToArray();
        changed[100] = 0;
        Check(!Recognizer.MatchesBlank(changed, blanks[0]), "a small mark prevents blank classification");
        Check(Recognizer.DifferenceFraction(blanks[0], blanks[0]) == 0, "identical images have no difference");
        Throws<InvalidOperationException>(() => recognizer.Read(frame, [], []), "missing calibration is an error");
    }

    private static T Pump<T>(Func<T> work)
    {
        // Capture sends messages to this UI thread; keep it pumping.
        var task = Task.Run(work);
        var deadline = Stopwatch.StartNew();
        while (!task.IsCompleted && deadline.Elapsed < TimeSpan.FromSeconds(5))
        {
            Application.DoEvents();
            Thread.Sleep(10);
        }
        if (!task.IsCompleted) throw new TimeoutException("Synthetic window capture timed out.");
        return task.GetAwaiter().GetResult();
    }

    private static void TestWindowCapture()
    {
        using var form = new Form
        {
            Text = "AACpipe OCR synthetic capture test", ClientSize = new Size(500, 200), ShowInTaskbar = false,
            StartPosition = FormStartPosition.Manual, Location = new Point(100, 100), TopMost = true, BackColor = Color.White,
        };
        form.Controls.Add(new Label { Text = "Hello partner", AutoSize = true, Location = new Point(20, 80), Font = new Font("Arial", 24) });
        form.Show();
        form.Activate();
        form.BringToFront();
        for (var i = 0; i < 20; i++) { Application.DoEvents(); Thread.Sleep(10); }
        var target = new WindowTarget(form.Handle, (uint)Environment.ProcessId, form.Text);
        var area = new[] { new Rectangle(10, 60, 480, 80) };

        var (setup, mode) = Pump(() => WindowCapture.CaptureForSetup(target));
        using (setup)
        {
            Check(mode == CaptureMode.Window, "applications that support window capture use it");
            Check(setup.Size == form.ClientSize, "capture matches client-area dimensions");
            Check(!WindowCapture.IsUniform(setup), "capture contains rendered content");
        }
        using (var screen = Pump(() => WindowCapture.Capture(target, CaptureMode.Screen, form.ClientSize, area)).Frame)
        {
            Check(screen.Size == form.ClientSize, "screen fallback matches client-area dimensions");
            Check(!WindowCapture.IsUniform(screen), "screen fallback contains rendered content");
        }
        using (var cover = new Form
        {
            Text = "cover", ShowInTaskbar = false, StartPosition = FormStartPosition.Manual, TopMost = true,
            FormBorderStyle = FormBorderStyle.None, Location = form.PointToScreen(new Point(150, 70)), Size = new Size(120, 50),
        })
        {
            cover.Show();
            for (var i = 0; i < 20; i++) { Application.DoEvents(); Thread.Sleep(10); }
            Throws<InvalidOperationException>(() => Pump(() => WindowCapture.Capture(target, CaptureMode.Screen, form.ClientSize, area)),
                "a covered chat area is refused in screen mode");
            Throws<InvalidOperationException>(() => WindowCapture.RequireVisible(target, form.ClientSize, area),
                "automatic sharing waits even if background window capture is supported");
            Check(Pump(() => WindowCapture.Capture(target, CaptureMode.Screen, form.ClientSize, [new Rectangle(10, 150, 480, 40)])).Frame is { } uncovered && uncovered.Size == form.ClientSize,
                "uncovered regions are still captured");
        }
        WindowCapture.RequireVisible(target, form.ClientSize, area);
        Check(true, "automatic sharing resumes after the chat area is uncovered");
        using var plain = new Bitmap(4, 4);
        using (var graphics = Graphics.FromImage(plain)) graphics.Clear(Color.Black);
        Check(WindowCapture.IsUniform(plain), "uniform failed captures are detected");
        Throws<InvalidOperationException>(() => WindowCapture.Capture(target, CaptureMode.Window, new Size(1, 1), area), "layout changes rejected");
        form.Hide();
        Throws<InvalidOperationException>(() => WindowCapture.RequireVisible(target, form.ClientSize, area), "automatic sharing waits for a hidden window");
        Throws<InvalidOperationException>(() => WindowCapture.Capture(target, CaptureMode.Screen, form.ClientSize, area), "unavailable window is not blank");
        Throws<InvalidOperationException>(() => WindowCapture.Capture(target with { ProcessId = uint.MaxValue }, CaptureMode.Window, form.ClientSize, area),
            "never attach to reused window from another process");
    }

    private static void TestProfile()
    {
        var directory = Path.Combine(Path.GetTempPath(), "aacpipe-ocr-profile-" + Guid.NewGuid());
        var file = Path.Combine(directory, "profile.json");
        Rectangle[] bands = [new(10, 10, 200, 80)];
        var blank = OcrProfile.SolidBlank(bands[0].Size, Color.White);
        var colours = OcrProfile.RememberBackground([blank], bands);
        Check(colours is { Length: 1 }, "a solid empty reference is remembered as a colour, not an image");
        var profile = new OcrProfile("Grid 3", 800, 600, bands, "eng", "Grid 3 - Voco Chat", colours, true, true);
        try
        {
            profile.Save(file);
            var restored = OcrProfile.Load(file)!;
            Check(restored.AutoShare && restored.SoleSource && restored.WindowTitle == profile.WindowTitle &&
                restored.Bands.SequenceEqual(bands), "capture identity, area and opt-in flags survive restart");
            Check(restored.RestoreBlank()![0].SequenceEqual(blank), "the saved colour restores the empty reference");
            var patterned = blank.ToArray();
            Array.Fill(patterned, (byte)0, 0, patterned.Length / 4);
            Check(OcrProfile.RememberBackground([patterned], bands) is null, "patterned references require recalibration, never a saved screenshot");
            (profile with { BackgroundColours = [] }).Save(file);
            Throws<InvalidDataException>(() => OcrProfile.Load(file), "invalid saved calibration is refused");
            File.WriteAllText(file, JsonSerializer.Serialize(new
            {
                profile.ProcessName, profile.Width, profile.Height, profile.Bands, profile.Language, BridgePath = "old-bridge.exe"
            }));
            var legacy = OcrProfile.Load(file)!;
            Check(!legacy.AutoShare && legacy.RestoreBlank() is null, "legacy profiles migrate without silently enabling OCR");
            using var process = Process.GetCurrentProcess();
            var first = new WindowTarget(1, (uint)process.Id, "first");
            var second = first with { Handle = 2, Title = "second" };
            var saved = profile with { ProcessName = process.ProcessName, WindowTitle = "second" };
            Check(saved.FindWindow([first, second]) == second, "saved window title wins when a process has multiple windows");
            Check((saved with { WindowTitle = "unknown" }).FindWindow([first, second]) is null, "ambiguous windows are not guessed on reconnect");
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    private static void WaitFor(Func<bool> ready, string message, int milliseconds = 10000)
    {
        var watch = Stopwatch.StartNew();
        while (!ready() && watch.ElapsedMilliseconds < milliseconds)
        {
            Application.DoEvents();
            Thread.Sleep(20);
        }
        Check(ready(), message);
    }

    private static void PumpFor(int milliseconds)
    {
        var watch = Stopwatch.StartNew();
        while (watch.ElapsedMilliseconds < milliseconds) { Application.DoEvents(); Thread.Sleep(20); }
    }

    private static void TestAutomaticSharing(string modelPath)
    {
        var directory = Path.Combine(Path.GetTempPath(), "aacpipe-ocr-auto-" + Guid.NewGuid());
        Directory.CreateDirectory(directory);
        var priorDirectory = Environment.GetEnvironmentVariable("AACPIPE_DATA_DIR");
        var priorLog = Environment.GetEnvironmentVariable("AACPIPE_TEST_BRIDGE_LOG");
        var log = Path.Combine(directory, "bridge.jsonl");
        var executable = Environment.ProcessPath!;
        using var source = new SyntheticWindowSource();
        MainForm? ocr = null;
        try
        {
            Environment.SetEnvironmentVariable("AACPIPE_DATA_DIR", directory);
            Environment.SetEnvironmentVariable("AACPIPE_TEST_BRIDGE_LOG", log);
            using var owner = Process.GetCurrentProcess();
            Rectangle[] bands = [new(10, 5, 980, 285)];
            new OcrProfile(owner.ProcessName, 1000, 300, bands, "eng", source.Window.Title,
                [Color.White.ToArgb()], true, true).Save();
            string Log()
            {
                if (!File.Exists(log)) return "";
                using var input = new FileStream(log, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                using var reader = new StreamReader(input);
                return reader.ReadToEnd();
            }

            ocr = new MainForm(true, executable, modelPath, source);
            ocr.Show();
            WaitFor(() => Log().Contains("\"text\":\"Hello partner\""), "saved setup starts sharing automatically without selecting, calibrating or pressing Start");

            Check(source.FramesCaptured >= 2, "automatic sharing captures and recognises stable synthetic frames before delivery");
            source.SetVisible(false);
            PumpFor(700);
            var before = Log();
            var beforeFrames = source.FramesCaptured;
            source.SetText([["Hello", "partner", "I", "want"], ["a", "drink", "please"]]);
            PumpFor(2600);
            Check(Log() == before && source.FramesCaptured == beforeFrames,
                "occlusion prevents capture and every bridge command, including clear");
            source.SetVisible(true);
            const string sentence = "\"text\":\"Hello partner I want a drink please\"";
            WaitFor(() => Log().Contains(sentence), "sharing resumes with fresh multi-line text when the chat area becomes visible again");
            ocr.Shutdown();
            ocr.Dispose();
            ocr = new MainForm(true, executable, modelPath, source);
            var beforeOcrRestart = Log().Length;
            ocr.Show();
            WaitFor(() => Log()[beforeOcrRestart..].Contains(sentence), "restarting OCR restores and resumes the saved source without setup");
            source.CloseWindow();
            PumpFor(700);
            var beforeRestart = Log();
            PumpFor(2300);
            Check(Log() == beforeRestart, "a closed source sends no clear or stale content");
            source.SetText([["Hello", "partner"]]);
            var beforeSourceRestart = Log().Length;
            source.ReopenWindow();
            WaitFor(() => Log()[beforeSourceRestart..].Contains("\"text\":\"Hello partner\""),
                "the remembered AAC window is reattached after its identity changes on restart");
            source.SetText([]);
            WaitFor(() => Log().Contains("\"clear\":true"), "a stable empty synthetic chat area sends clear after automatic resumption");
            ocr.Shutdown();
            ocr.Dispose();
            (OcrProfile.Load()! with { AutoShare = false }).Save();
            var beforeOptOut = Log();
            var beforeOptOutFrames = source.FramesCaptured;
            ocr = new MainForm(true, executable, modelPath, source);
            ocr.Show();
            PumpFor(1200);
            Check(Log() == beforeOptOut && source.FramesCaptured == beforeOptOutFrames,
                "saved automatic-sharing opt-out prevents capture and delivery after restart");
        }
        catch
        {
            Console.Error.WriteLine("Automatic sharing fixture status: " +
                string.Join(" / ", ocr?.Controls.OfType<Label>().Select(label => label.Text) ?? []));
            throw;
        }
        finally
        {
            ocr?.Shutdown();
            ocr?.Dispose();
            Environment.SetEnvironmentVariable("AACPIPE_DATA_DIR", priorDirectory);
            Environment.SetEnvironmentVariable("AACPIPE_TEST_BRIDGE_LOG", priorLog);
            Directory.Delete(directory, recursive: true);
        }
    }

    private static void TestSetup(string modelPath)
    {
        var directory = Path.Combine(Path.GetTempPath(), "aacpipe-ocr-setup-" + Guid.NewGuid());
        Directory.CreateDirectory(directory);
        var previousDirectory = Environment.GetEnvironmentVariable("AACPIPE_DATA_DIR");
        var previousLog = Environment.GetEnvironmentVariable("AACPIPE_TEST_BRIDGE_LOG");
        var previousSource = Environment.GetEnvironmentVariable("AACPIPE_TEST_BRIDGE_SOURCE");
        var log = Path.Combine(directory, "bridge.jsonl");
        using var source = new SyntheticWindowSource();
        static IEnumerable<Control> Descendants(Control root) =>
            root.Controls.Cast<Control>().SelectMany(control => new[] { control }.Concat(Descendants(control)));
        string Log()
        {
            if (!File.Exists(log)) return "";
            using var input = new FileStream(log, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var reader = new StreamReader(input);
            return reader.ReadToEnd();
        }
        try
        {
            Environment.SetEnvironmentVariable("AACPIPE_DATA_DIR", directory);
            Environment.SetEnvironmentVariable("AACPIPE_TEST_BRIDGE_LOG", log);
            using var setup = new MainForm(false, Environment.ProcessPath!, modelPath, source);
            setup.Show();
            var controls = Descendants(setup).ToList();
            var start = controls.OfType<Button>().Single(button => button.Text == "3. Start");
            var capture = controls.OfType<Button>().Single(button => button.Text.StartsWith("2. Capture"));
            var windows = controls.OfType<ComboBox>().Single();
            var advanced = controls.OfType<CheckBox>().Single(box => box.Text.StartsWith("Advanced options"));
            windows.SelectedIndex = 0;
            PumpFor(350);
            Check(source.FramesCaptured == 0 && !start.Enabled && !File.Exists(log), "choosing a window does not capture or share");
            capture.PerformClick();
            WaitFor(() => capture.Enabled && advanced.Checked && source.FramesCaptured == 1 &&
                setup.Controls.OfType<Label>().Any(label => label.Text.StartsWith("Captured ")), "step 2 captures one setup frame");
            Check(!start.Enabled && advanced.Checked, "a missing area opens Advanced without accepting a populated message: " +
                $"start={start.Enabled}, advanced={advanced.Checked}, " +
                string.Join(" / ", setup.Controls.OfType<Label>().Select(label => label.Text)));
            source.SetSetupBar();
            capture.PerformClick();
            WaitFor(() => start.Enabled, "step 2 finds and calibrates an empty chat bar without a saved profile");
            Check(controls.OfType<BandSelector>().Single().Bands.Count == 1, "the guessed chat area is available for Advanced correction");
            source.SetText([["Hello", "partner"]]);
            var beforePopulated = source.FramesCaptured;
            capture.PerformClick();
            WaitFor(() => capture.Enabled && source.FramesCaptured > beforePopulated &&
                setup.Controls.OfType<Label>().Any(label => label.Text.Contains("Clear the message and capture again")), "capture of the populated saved area completes");
            Check(!start.Enabled, "a populated message bar is not accepted as the empty reference");
            source.SetText([]);
            var frames = source.FramesCaptured;
            capture.PerformClick();
            WaitFor(() => start.Enabled, "capture of an empty saved area sets its blank reference");
            PumpFor(400);
            Check(source.FramesCaptured == frames + 1 && !File.Exists(log), "calibration does not start sharing before step 3");
            foreach (var refusedSource in new[] { "direct", "missing" })
            {
                Environment.SetEnvironmentVariable("AACPIPE_TEST_BRIDGE_SOURCE", refusedSource);
                start.PerformClick();
                WaitFor(() => start.Enabled && setup.Controls.OfType<Label>().Any(label => label.Text.Contains("Enable OCR source")),
                    "Start refuses a Publisher without confirmed OCR ownership: " + refusedSource);
            }
            Check(source.FramesCaptured == frames + 1, "source refusal performs no OCR capture");
            Environment.SetEnvironmentVariable("AACPIPE_TEST_BRIDGE_SOURCE", "ocr");
            source.SetText([["Hello", "partner"]]);
            start.PerformClick();
            try
            {
                WaitFor(() => Log().Contains("\"text\":\"Hello partner\""),
                    "step 3 verifies OCR ownership and shares stable text");
            }
            catch
            {
                Console.Error.WriteLine("Setup fixture: " +
                    string.Join(" / ", setup.Controls.OfType<Label>().Select(label => label.Text)) +
                    $" Frames: {source.FramesCaptured}. Bridge: " + Log());
                throw;
            }
            setup.Shutdown();
        }
        finally
        {
            Environment.SetEnvironmentVariable("AACPIPE_DATA_DIR", previousDirectory);
            Environment.SetEnvironmentVariable("AACPIPE_TEST_BRIDGE_LOG", previousLog);
            Environment.SetEnvironmentVariable("AACPIPE_TEST_BRIDGE_SOURCE", previousSource);
            Directory.Delete(directory, recursive: true);
        }
    }

    private sealed class SyntheticWindowSource : IOcrWindowSource, IDisposable
    {
        private readonly object sync = new();
        private Bitmap frame = ChatBar(new Size(1000, 300), [["Hello", "partner"]]);
        private bool visible = true;
        private bool available = true;
        private int framesCaptured;
        private WindowTarget window = new(1, (uint)Environment.ProcessId, "Synthetic AAC message bar");
        internal WindowTarget Window { get { lock (sync) return window; } }
        internal int FramesCaptured { get { lock (sync) return framesCaptured; } }

        public List<WindowTarget> ListWindows() { lock (sync) return available ? [window] : []; }
        public WindowTarget? FindSaved(OcrProfile profile)
        {
            lock (sync) return available && profile.WindowTitle == window.Title ? window : null;
        }
        public bool IsAvailable(WindowTarget target) { lock (sync) return available && target == window; }
        public void BringToFront(WindowTarget target) { }
        public (Bitmap Frame, CaptureMode Mode) CaptureForSetup(WindowTarget target) =>
            Capture(target, CaptureMode.Screen, new Size(1000, 300), []);
        public void RequireVisible(WindowTarget target, Size expectedSize, IReadOnlyList<Rectangle> regions)
        {
            lock (sync)
            {
                if (!IsAvailable(target)) throw new InvalidOperationException("Synthetic source is closed.");
                if (!visible) throw new InvalidOperationException("Synthetic chat area is covered.");
                if (frame.Size != expectedSize || regions.Any(region => !new Rectangle(Point.Empty, frame.Size).Contains(region)))
                    throw new InvalidOperationException("Synthetic source size changed.");
            }
        }
        public (Bitmap Frame, CaptureMode Mode) Capture(WindowTarget target, CaptureMode mode, Size expectedSize, IReadOnlyList<Rectangle> regions)
        {
            lock (sync)
            {
                RequireVisible(target, expectedSize, regions);
                framesCaptured++;
                return ((Bitmap)frame.Clone(), CaptureMode.Screen);
            }
        }
        internal void SetVisible(bool value) { lock (sync) visible = value; }
        internal void CloseWindow() { lock (sync) available = false; }
        internal void ReopenWindow()
        {
            lock (sync)
            {
                window = window with { Handle = window.Handle + 1 };
                available = true;
            }
        }
        internal void SetText(IReadOnlyList<string[]> text)
        {
            lock (sync)
            {
                frame.Dispose();
                frame = ChatBar(new Size(1000, 300), text);
            }
        }
        internal void SetSetupBar()
        {
            lock (sync)
            {
                frame.Dispose();
                frame = new Bitmap(1000, 300);
                using var graphics = Graphics.FromImage(frame);
                graphics.Clear(Color.LightGray);
                graphics.FillRectangle(Brushes.White, 10, 10, 980, 130);
            }
        }
        public void Dispose() { lock (sync) frame.Dispose(); }
    }

    private static void TestCompanionCommands()
    {
        var directory = Path.Combine(Path.GetTempPath(), "aacpipe-ocr-commands-" + Guid.NewGuid());
        var executable = Path.Combine(AppContext.BaseDirectory, "aacpipe-ocr.exe");
        ProcessStartInfo Command(params string[] args)
        {
            var start = new ProcessStartInfo(executable) { UseShellExecute = false };
            start.Environment["AACPIPE_DATA_DIR"] = directory;
            foreach (var arg in args) start.ArgumentList.Add(arg);
            return start;
        }
        using var companion = Process.Start(Command("--background"))!;
        try
        {
            PumpFor(1200);
            using (var show = Process.Start(Command())!)
            {
                Check(show.WaitForExit(5000) && show.ExitCode == 0, "opening setup a second time signals the existing process instead of duplicating it");
            }
            WaitFor(() => { companion.Refresh(); return companion.MainWindowHandle != 0; },
                "AACpipe can show the hidden companion's setup window");
            using var quit = Process.Start(Command("--quit"))!;
            Check(quit.WaitForExit(5000) && companion.WaitForExit(5000), "AACpipe can stop its companion without a confirmation dialog");
        }
        finally
        {
            if (!companion.HasExited) { companion.Kill(entireProcessTree: true); companion.WaitForExit(); }
            if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
        }
    }
}