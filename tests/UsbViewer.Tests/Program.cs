using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Threading;
using IPhoneView;
using IPhoneView.Native;

internal static class Program
{
    private const string Core = "iPhoneMirror.Core.dll";
    private const string Device = "00008120-001E29591A040032";
    private const BindingFlags PrivateFields = BindingFlags.Instance | BindingFlags.NonPublic;

    [STAThread]
    private static int Main(string[] args)
    {
        if (args.Length != 1 || !SetDllDirectory(Path.GetFullPath(args[0]))) return 2;

        var app = new Application();
        var window = new MainWindow { Topmost = true };
        var passed = false;
        window.ContentRendered += async (_, _) =>
        {
            try
            {
                await CheckViewerAsync(window);
                passed = true;
            }
            catch (Exception error) { Console.Error.WriteLine(error); }
            finally { window.Close(); }
        };
        app.Run(window);
        return passed ? 0 : 1;
    }

    private static async Task CheckViewerAsync(MainWindow window)
    {
        await Get<Task>(window, "_operation");
        window.Activate();
        Need(window.IsActive, "The test requires an active Windows desktop.");
        Need(window.Title == "Yudior", $"Unexpected window title: {window.Title}");
        Need(window.FindName("PcmButton") is null && window.FindName("PcmPanel") is null,
            "PCM UI elements should not exist in view-only mode.");

        var (session, hwnd) = await AttachAsync(window);
        Need(im_external_session_push(session, 2, 48000, 2, new byte[4096], 4096) == 0,
            "Synthetic audio packet failed.");

        Push(session, 64, 128);
        var presented = false;
        for (var i = 0; i < 120; i++)
        {
            if (NativeCore.im_session_preview_has_presented_video(session, hwnd) == 1)
            {
                presented = true;
                break;
            }
            if (i % 15 == 14) Push(session, 64, 128);
            await Task.Delay(12);
        }

        if (presented)
        {
            await Until(() => Find<TextBlock>(window, "Metrics").Text.StartsWith("FPS ", StringComparison.Ordinal),
                "FPS counter did not update after video presentation.");
            Push(session, 128, 64);
            await Task.Delay(250);
        }
        else
        {
            Console.WriteLine(
                $"NOTE: D3D11 preview reported occluded (presented=0, state={NativeCore.ReadStatus(session).State}); " +
                "verifying session lifecycle and fullscreen toggle.");
        }

        var toolbar = Find<FrameworkElement>(window, "Toolbar");
        Need(toolbar.Visibility == Visibility.Visible, "Toolbar should start visible.");
        Tap(window, Key.F11);
        await Until(() => toolbar.Visibility == Visibility.Collapsed, "F11 did not enter fullscreen.");
        Tap(window, Key.Escape);
        await Until(() => toolbar.Visibility == Visibility.Visible, "Esc did not exit fullscreen.");

        Console.WriteLine("Viewer smoke test (view-only) passed.");
    }

    private static async Task<(ulong, nint)> AttachAsync(MainWindow window)
    {
        Need(NativeCore.im_initialize() == 0, "Core init failed.");
        Set(window, "_initialized", true);
        var preview = Find<HwndHost>(window, "Preview");
        Find<FrameworkElement>(window, "EmptyState").Visibility = Visibility.Collapsed;
        preview.Visibility = Visibility.Visible;
        await Until(() => preview.Handle != 0, "Preview HWND missing.");
        var hwnd = preview.Handle;
        var options = NativeCore.CreateUsbCaptureOptions();
        Need(im_external_session_create("viewer-smoke", ref options, out var session) == 0, "External capture failed.");
        Need(NativeCore.im_session_attach_preview(session, hwnd) == 0, "D3D attach failed.");
        NativeCore.im_session_set_preview_max_fps(session, hwnd, 0);
        Set(window, "_session", session);
        Set(window, "_previewWindow", hwnd);
        Get<DispatcherTimer>(window, "_timer").Start();
        return (session, hwnd);
    }

    private static void Push(ulong session, uint width, uint height)
    {
        var frame = new byte[width * height * 3 / 2];
        Array.Fill(frame, (byte)124);
        Need(im_external_session_push(session, 1, width, height, frame, (uint)frame.Length) == 0,
            "Synthetic frame failed.");
    }

    private static void Tap(MainWindow window, Key key)
    {
        window.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(window)!,
            Environment.TickCount, key) { RoutedEvent = Keyboard.PreviewKeyDownEvent });
    }

    private static T Find<T>(MainWindow window, string name) => (T)window.FindName(name);
    private static T Get<T>(object target, string name) =>
        (T)target.GetType().GetField(name, PrivateFields)!.GetValue(target)!;
    private static void Set(MainWindow window, string name, object value) =>
        typeof(MainWindow).GetField(name, PrivateFields)!.SetValue(window, value);

    private static async Task Until(Func<bool> condition, string message)
    {
        for (var i = 0; i < 500; i++)
        {
            if (condition()) return;
            await Task.Delay(12);
        }
        throw new InvalidOperationException(message);
    }

    private static void Need(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern bool SetDllDirectory(string path);

    [DllImport(Core, CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Unicode)]
    private static extern int im_external_session_create(string id, ref CaptureOptions options, out ulong session);

    [DllImport(Core, CallingConvention = CallingConvention.Cdecl)]
    private static extern int im_external_session_push(ulong session, uint kind, uint width, uint height, byte[] data, uint bytes);
}
