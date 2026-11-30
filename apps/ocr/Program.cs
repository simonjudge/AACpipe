namespace AACpipe.Ocr;

internal static class Program
{
    [STAThread]
    private static void Main(string[] args)
    {
        var profileKey = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes(OcrProfile.FilePath.ToUpperInvariant())));
        var scope = @"Local\AACpipe.Ocr." + System.Security.Principal.WindowsIdentity.GetCurrent().User!.Value + "." + profileKey;
        using var instance = new Mutex(false, scope, out var first);
        using var show = new EventWaitHandle(false, EventResetMode.AutoReset, scope + ".Show");
        using var quit = new EventWaitHandle(false, EventResetMode.AutoReset, scope + ".Quit");
        if (args.Contains("--quit"))
        {
            if (!first) quit.Set();
            return;
        }
        if (!first)
        {
            if (!args.Contains("--background")) show.Set();
            return;
        }
        ApplicationConfiguration.Initialize();
        using var form = new MainForm(args.Contains("--background"));
        using var commands = new System.Windows.Forms.Timer { Interval = 200 };
        commands.Tick += (_, _) =>
        {
            if (quit.WaitOne(0)) form.Shutdown();
            else if (show.WaitOne(0)) form.ShowSetup();
        };
        commands.Start();
        Application.Run(form);
    }
}
