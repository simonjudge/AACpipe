using System.Text.Json;

namespace AACpipe.Ocr;

internal sealed record OcrProfile(string ProcessName, int Width, int Height, Rectangle[] Bands, string Language,
    string? WindowTitle = null, int[]? BackgroundColours = null, bool AutoShare = false, bool SoleSource = false)
{
    internal static string FilePath => Environment.GetEnvironmentVariable("AACPIPE_DATA_DIR") is { Length: > 0 } directory
        ? Path.Combine(directory, "ocr", "profile.json")
        : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AACpipe.Ocr", "profile.json");

    internal void Save()
    {
        Save(FilePath);
    }

    internal void Save(string filePath)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(filePath)!);
        var temporary = filePath + ".tmp";
        File.WriteAllText(temporary, JsonSerializer.Serialize(this));
        File.Move(temporary, filePath, overwrite: true);
    }

    internal static OcrProfile? Load() => Load(FilePath);

    internal static OcrProfile? Load(string filePath)
    {
        if (!File.Exists(filePath)) return null;
        var profile = JsonSerializer.Deserialize<OcrProfile>(File.ReadAllText(filePath))
            ?? throw new InvalidDataException("The OCR profile is empty.");
        var bounds = new Rectangle(0, 0, profile.Width, profile.Height);
        if (profile.Width < 1 || profile.Height < 1 || profile.Width > 8192 || profile.Height > 8192 ||
            profile.Bands is null || profile.Bands.Length is < 1 or > 12 ||
            profile.Bands.Any(band => band.Width < 8 || band.Height < 8 || !bounds.Contains(band)) ||
            profile.Bands.Where((band, index) => profile.Bands.Skip(index + 1).Any(band.IntersectsWith)).Any() ||
            string.IsNullOrWhiteSpace(profile.ProcessName) ||
            !System.Text.RegularExpressions.Regex.IsMatch(profile.Language ?? "", @"^[a-zA-Z0-9_]+(?:\+[a-zA-Z0-9_]+)*$") ||
            (profile.BackgroundColours is not null && profile.BackgroundColours.Length != profile.Bands.Length))
            throw new InvalidDataException("The saved OCR profile is invalid. Select and save new text bands.");
        return profile;
    }

    internal List<byte[]>? RestoreBlank()
    {
        if (BackgroundColours is null) return null;
        return Bands.Select((band, index) => SolidBlank(band.Size, Color.FromArgb(BackgroundColours[index]))).ToList();
    }

    internal static byte[] SolidBlank(Size size, Color colour)
    {
        var pixels = new byte[checked(size.Width * size.Height * 4)];
        for (var o = 0; o < pixels.Length; o += 4)
            (pixels[o], pixels[o + 1], pixels[o + 2], pixels[o + 3]) = (colour.B, colour.G, colour.R, 255);
        return pixels;
    }

    internal static int[]? RememberBackground(IReadOnlyList<byte[]> blanks, IReadOnlyList<Rectangle> bands)
    {
        var colours = blanks.Select(Recognizer.Background).ToArray();
        // Never save screenshots. Only a nearly solid empty bar (allowing a cursor) can be restored from colours.
        if (blanks.Where((blank, i) =>
            Recognizer.DifferenceFraction(blank, SolidBlank(bands[i].Size, colours[i])) > 0.005).Any()) return null;
        return colours.Select(colour => colour.ToArgb()).ToArray();
    }

    internal WindowTarget? FindWindow(IReadOnlyList<WindowTarget> windows)
    {
        var candidates = windows.Where(window =>
        {
            try
            {
                using var process = System.Diagnostics.Process.GetProcessById((int)window.ProcessId);
                return process.ProcessName.Equals(ProcessName, StringComparison.OrdinalIgnoreCase);
            }
            catch (ArgumentException) { return false; }
            catch (InvalidOperationException) { return false; }
        }).ToList();
        var exact = candidates.Where(window => window.Title == WindowTitle).ToList();
        if (exact.Count == 1) return exact[0];
        // Grid's title changes with its page. Only known AAC apps may reconnect by process alone.
        return candidates.Count == 1 && ChatAreaFinder.Score(ProcessName, "", null) > 0 ? candidates[0] : null;
    }
}
