namespace AACpipe.Ocr;

internal interface IOcrWindowSource
{
    List<WindowTarget> ListWindows();
    WindowTarget? FindSaved(OcrProfile profile);
    bool IsAvailable(WindowTarget target);
    void RequireVisible(WindowTarget target, Size expectedSize, IReadOnlyList<Rectangle> regions);
    (Bitmap Frame, CaptureMode Mode) Capture(WindowTarget target, CaptureMode mode, Size expectedSize, IReadOnlyList<Rectangle> regions);
}

internal sealed class OcrWindowSource : IOcrWindowSource
{
    public List<WindowTarget> ListWindows() => WindowCapture.ListWindows();
    public WindowTarget? FindSaved(OcrProfile profile) => profile.FindWindow(ListWindows());
    public bool IsAvailable(WindowTarget target) => WindowCapture.IsAvailable(target);
    public void RequireVisible(WindowTarget target, Size expectedSize, IReadOnlyList<Rectangle> regions) =>
        WindowCapture.RequireVisible(target, expectedSize, regions);
    public (Bitmap Frame, CaptureMode Mode) Capture(WindowTarget target, CaptureMode mode, Size expectedSize, IReadOnlyList<Rectangle> regions) =>
        WindowCapture.Capture(target, mode, expectedSize, regions);
}
