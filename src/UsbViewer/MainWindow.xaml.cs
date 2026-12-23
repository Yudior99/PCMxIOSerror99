using System.ComponentModel;
using System.Diagnostics;
using System.Windows;
using System.Windows.Input;
using System.Windows.Threading;
using IPhoneView.Native;
using DriverThemeService = IPhoneMirror.DriverInstaller.Services.DriverThemeService;
using DriverWindow = IPhoneMirror.DriverInstaller.MainWindow;

namespace IPhoneView;

public partial class MainWindow : Window
{
    private sealed class Device(string id, string name) : INotifyPropertyChanged
    {
        private (uint Width, uint Height) _resolution;

        public string Id { get; } = id;
        public string DisplayName => _resolution.Width == 0 ? name : $"{name} ({_resolution.Width}x{_resolution.Height})";

        public event PropertyChangedEventHandler? PropertyChanged;

        public void SetResolution(uint width, uint height)
        {
            if (_resolution == (width, height)) return;
            _resolution = (width, height);
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(DisplayName)));
        }
    }

    private readonly DispatcherTimer _timer;
    private readonly Mutex _viewerGate = new(false, @"Local\IPhoneView.UsbViewer");
    private Task _operation = Task.CompletedTask;
    private ulong _session;
    private nint _previewWindow;
    private bool _initialized;
    private bool _ownsViewerGate;
    private bool _busy;
    private bool _closing;
    private bool _canClose;
    private bool _fullscreen;
    private WindowState _previousWindowState;
    private DriverWindow? _driverWindow;

    public MainWindow()
    {
        InitializeComponent();
        _timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(200) };
        _timer.Tick += PollCapture;
        Loaded += (_, _) => Run(RefreshDevicesAsync);
        ShowIdle("Đang dò");
    }

    private void Refresh_Click(object sender, RoutedEventArgs e) => Run(RefreshDevicesAsync);

    private void Settings_Click(object sender, RoutedEventArgs e)
    {
        if (_session != 0 || _busy || _closing) return;
        if (_driverWindow is not null)
        {
            if (_driverWindow.WindowState == WindowState.Minimized)
                _driverWindow.WindowState = WindowState.Normal;
            _driverWindow.Activate();
            return;
        }

        DriverThemeService.InitializeForViewer();
        _driverWindow = new DriverWindow(previewOnly: false, offerOfflineInstall: true)
        { Owner = this, ShowInTaskbar = false };
        _driverWindow.Closed += (_, _) =>
        {
            _driverWindow = null;
            UpdateButtons();
        };
        _driverWindow.Show();
        UpdateButtons();
    }

    private async void Repair_Click(object sender, RoutedEventArgs e)
    {
        if (_busy || _closing || _driverWindow is not null) return;
        var needsDriverCheck = false;
        Run(async () => needsDriverCheck = await RepairUsbAsync());
        await _operation;
        // Mở cửa sổ driver sau khi thao tác trước đã xong.
        if (needsDriverCheck && !_closing) Settings_Click(sender, e);
    }

    // Trả về true nếu cần người dùng kiểm tra driver.
    private async Task<bool> RepairUsbAsync()
    {
        ShowIdle("Đang tự sửa", "Đang đóng phiên cũ và dò lại iPhone.");
        ResetViewerWindow();
        if (await ReleaseSessionAsync() != 0)
        {
            ShowIdle("Cần cắm lại iPhone", "Rút và cắm lại iPhone, rồi bấm Tự sửa lỗi USB.");
            return false;
        }

        await RefreshDevicesAsync();
        if (_closing || Devices.Items.Count > 0) return false;

        var environment = await Task.Run(NativeCore.ReadEnvironment);
        if (environment.PhysicalAppleUsbDevices == 0)
        {
            ShowIdle("Windows chưa thấy iPhone",
                "Đổi cáp dữ liệu hoặc cổng USB, mở khóa iPhone, rồi bấm Tự sửa lỗi USB.");
            return false;
        }

        if (environment.AppleMobileDeviceServiceRunning == 0)
        {
            ShowIdle("Đang khởi động dịch vụ Apple", "Chọn Yes nếu Windows hỏi quyền quản trị.");
            if (await RestartAppleServiceAsync())
            {
                await Task.Delay(3000);
                await RefreshDevicesAsync();
                if (_closing || Devices.Items.Count > 0) return false;
            }
        }

        ShowIdle("Chưa sửa được",
            "Trong cửa sổ driver, bấm Quét. Sau đó cắm lại iPhone và bấm Làm mới.");
        return true;
    }

    private static async Task<bool> RestartAppleServiceAsync()
    {
        var powershell = System.IO.Path.Combine(Environment.SystemDirectory,
            @"WindowsPowerShell\v1.0\powershell.exe");
        var start = new ProcessStartInfo(powershell,
            "-NoProfile -Command \"Restart-Service -Name 'Apple Mobile Device Service' -Force -ErrorAction Stop\"")
        {
            UseShellExecute = true,
            Verb = "runas",
            WindowStyle = ProcessWindowStyle.Hidden
        };

        try
        {
            using var process = Process.Start(start);
            if (process is null) return false;
            await process.WaitForExitAsync();
            return process.ExitCode == 0;
        }
        catch (Win32Exception)
        {
            return false; // Người dùng từ chối quyền quản trị.
        }
    }

    private void About_Click(object sender, RoutedEventArgs e) => MessageBox.Show(this,
        "Yudior - bản sửa đổi ngày 23/12/2026 từ PCM x IOS.\n\n" +
        "PCM x IOS: Copyright (c) 2026 PCMxIOS\n" +
        "https://github.com/Hoaibaolms/PCMxIOSerror\n\n" +
        "Dựa trên iPhoneMirror: Copyright (c) 2026 RayrenSX và các cộng tác viên\n" +
        "https://github.com/RayrenSX/iPhoneMirror\n\n" +
        "Giấy phép GPL-3.0, không kèm bảo hành. Xem LICENSE và THIRD_PARTY_NOTICES.md.",
        "Nguồn và giấy phép");

    private void Capture_Click(object sender, RoutedEventArgs e)
    {
        if (_session != 0)
        {
            Run(DisconnectAsync);
        }
        else if (Devices.SelectedItem is Device device)
        {
            Run(() => StartCaptureAsync(device));
        }
    }

    private async Task DisconnectAsync()
    {
        ShowIdle("Đang ngắt chiếu", "App sẽ tự dò lại iPhone khi kết nối USB đã được dọn.");
        ResetViewerWindow();

        var result = await ReleaseSessionAsync();
        if (_closing) return;
        if (result != 0)
        {
            ShowIdle("Cần cắm lại iPhone",
                "Windows chưa xác nhận khôi phục USB. Rút và cắm lại iPhone, rồi bấm Làm mới.");
            return;
        }

        await RefreshDevicesAsync();
    }

    private void Run(Func<Task> action)
    {
        if (_busy || _closing) return;
        _operation = RunAsync(action);
    }

    private async Task RunAsync(Func<Task> action)
    {
        _busy = true;
        UpdateButtons();
        try
        {
            await action();
        }
        catch (Exception error)
        {
            if (!_closing) ShowIdle("Có lỗi khi chiếu", error.Message);
        }
        finally
        {
            _busy = false;
            UpdateButtons();
        }
    }

    private async Task RefreshDevicesAsync()
    {
        var selection = Devices.SelectedValue as string;
        if (!_ownsViewerGate) _ownsViewerGate = await WaitForViewerGateAsync();
        if (!_ownsViewerGate || _closing) return;

        ShowIdle("Đang dò");
        if (!_initialized)
        {
            var result = await Task.Run(NativeCore.im_initialize);
            if (result != 0)
                throw new InvalidOperationException($"Không khởi tạo được bộ chiếu USB (mã {result}).");
            _initialized = true;
        }

        var (environment, connected) = await Task.Run(() =>
            (NativeCore.ReadEnvironment(), NativeCore.EnumerateDevices()));
        var devices = connected
            .Where(device => device.UsbConnected != 0 && !string.IsNullOrWhiteSpace(device.Udid))
            .Select(device => new Device(device.Udid, string.IsNullOrWhiteSpace(device.Name) ? "iPhone" : device.Name))
            .ToArray();
        Devices.ItemsSource = devices;
        Devices.SelectedItem = devices.FirstOrDefault(device => device.Id == selection) ?? devices.FirstOrDefault();

        if (devices.Length > 0)
        {
            ShowIdle("Sẵn sàng");
        }
        else if (environment.PhysicalAppleUsbDevices != 0 && environment.AppleMobileDeviceServiceRunning == 0)
        {
            ShowIdle("Thiếu Apple Mobile Device Service",
                "Windows đã nhận iPhone. Bấm nút bánh răng để kiểm tra hỗ trợ USB, rồi bấm Làm mới.");
        }
        else
        {
            ShowIdle("Chưa tìm thấy iPhone");
        }
    }

    private async Task<bool> WaitForViewerGateAsync()
    {
        // Acquire and release on the WPF dispatcher, even while the window
        // is hidden during teardown. A new window cannot start USB early.
        while (!_closing)
        {
            try
            {
                if (_viewerGate.WaitOne(0)) return true;
            }
            catch (AbandonedMutexException)
            {
                return true;
            }

            ShowIdle("Đang chờ phiên trước",
                "Cửa sổ sẽ dò iPhone khi phiên chiếu trước đã đóng.");
            await Task.Delay(200);
        }
        return false;
    }

    private async Task StartCaptureAsync(Device device)
    {
        EmptyState.Visibility = Visibility.Collapsed;
        Preview.Visibility = Visibility.Visible;
        var preview = Preview.Handle;
        if (preview == 0)
            throw new InvalidOperationException("Không mở được vùng hiển thị.");

        try { _session = await Task.Run(() => CreateSession(device.Id, preview)); }
        catch
        {
            await ReleaseSessionAsync();
            throw;
        }
        _previewWindow = preview;
        if (!_closing) _timer.Start();
    }

    private static ulong CreateSession(string id, nint preview)
    {
        var options = NativeCore.CreateUsbCaptureOptions();
        var result = NativeCore.im_usb_viewer_session_create(id, ref options, out var session);
        if (result != 0 || session == 0)
            throw new InvalidOperationException(
                $"Không mở được phiên USB (mã {result}). Kiểm tra cáp, mở khóa iPhone và bấm nút bánh răng để kiểm tra driver.");

        try
        {
            result = NativeCore.im_session_attach_preview(session, preview);
            if (result != 0)
                throw new InvalidOperationException($"Không gắn được vùng xem D3D11 (mã {result}).");
            result = NativeCore.im_session_set_preview_max_fps(session, preview, 0);
            if (result != 0)
                throw new InvalidOperationException($"Không đặt được chế độ hiển thị D3D11 (mã {result}).");
            return session;
        }
        catch
        {
            NativeCore.im_session_destroy(session);
            throw;
        }
    }

    private void PollCapture(object? sender, EventArgs e)
    {
        if (_session == 0 || _busy || _closing) return;
        try
        {
            var capture = NativeCore.ReadStatus(_session);
            if (capture.FailureKind == CaptureFailureKind.DeviceDisconnected)
            {
                Run(() => RecoverAsync("Đã ngắt kết nối",
                    "Cắm lại iPhone, bấm Làm mới rồi Bắt đầu.", disconnected: true));
                return;
            }

            if (capture.State is CaptureState.Error or CaptureState.Stopped)
            {
                var instructions = capture.FailureKind switch
                {
                    CaptureFailureKind.Driver or CaptureFailureKind.UsbConnection =>
                        "Kiểm tra cáp và bấm nút bánh răng để kiểm tra trạng thái USB.",
                    CaptureFailureKind.NoVideoFrames or CaptureFailureKind.Timeout =>
                        "Mở khóa iPhone rồi bấm Bắt đầu để thử lại.",
                    _ => $"Bấm Bắt đầu để thử lại. Mã chẩn đoán: {capture.ErrorCode}."
                };
                Run(() => RecoverAsync("Phiên chiếu đã kết thúc", instructions));
                return;
            }

            var presented = NativeCore.im_session_preview_has_presented_video(_session, _previewWindow);
            if (presented < 0)
            {
                Run(() => RecoverAsync("Đã mất vùng hiển thị", "Bấm Bắt đầu để mở phiên mới."));
                return;
            }

            if (presented == 1 && capture.Width != 0 && capture.Height != 0)
            {
                if (Devices.SelectedItem is Device device) device.SetResolution(capture.Width, capture.Height);
                Metrics.Text = $"FPS {capture.Fps:F0}";
            }
        }
        catch (Exception error)
        {
            Run(() => RecoverAsync("Lỗi phiên chiếu", error.Message));
        }
    }

    private async Task RecoverAsync(string title, string detail, bool disconnected = false)
    {
        ShowIdle(title, detail);
        if (disconnected) ResetViewerWindow();
        else if (_fullscreen) ToggleFullscreen();
        await ReleaseSessionAsync();
    }

    private void ResetViewerWindow()
    {
        if (_fullscreen) ToggleFullscreen();
        if (WindowState == WindowState.Maximized) WindowState = WindowState.Normal;
        Devices.ItemsSource = null;
    }

    private async Task<int> ReleaseSessionAsync()
    {
        _timer.Stop();
        var session = _session;
        var preview = _previewWindow;
        _session = 0;
        _previewWindow = 0;
        UpdateButtons();
        if (session == 0) return 0;
        return await Task.Run(() =>
        {
            try
            {
                NativeCore.im_session_detach_preview(session, preview);
                return NativeCore.im_session_stop(session);
            }
            finally
            {
                NativeCore.im_session_destroy(session);
            }
        });
    }

    private void Device_SelectionChanged(object sender, RoutedEventArgs e) => UpdateButtons();

    private void UpdateButtons()
    {
        var ready = !_busy && !_closing;
        CaptureButton.Content = _session == 0 ? "Bắt đầu" : "Ngắt";
        CaptureButton.IsEnabled = ready && _driverWindow is null &&
            (_session != 0 || Devices.SelectedItem is Device);
        RefreshButton.IsEnabled = Devices.IsEnabled = ready && _session == 0;
        SettingsButton.IsEnabled = ready && _session == 0;
        RepairButton.IsEnabled = ready && _driverWindow is null;
    }

    private void ShowIdle(string title, string? detail = null)
    {
        Preview.Visibility = Visibility.Hidden;
        EmptyState.Visibility = Visibility.Visible;
        EmptyTitle.Text = title;
        EmptyDetail.Text = detail ?? string.Empty;
        EmptyDetail.Visibility = detail is null ? Visibility.Collapsed : Visibility.Visible;
        if (Devices.SelectedItem is Device device) device.SetResolution(0, 0);
        Metrics.Text = string.Empty;
    }

    private void Fullscreen_Click(object sender, RoutedEventArgs e) => ToggleFullscreen();

    private void Window_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.System && e.SystemKey == Key.F4) return;
        var key = e.Key switch
        {
            Key.ImeProcessed => e.ImeProcessedKey,
            Key.System => e.SystemKey,
            _ => e.Key
        };
        if (key == Key.F11 || (key == Key.Escape && _fullscreen))
        {
            if (!e.IsRepeat) ToggleFullscreen();
            e.Handled = true;
        }
    }

    private void ToggleFullscreen()
    {
        if (!_fullscreen) _previousWindowState = WindowState;
        _fullscreen = !_fullscreen;
        Toolbar.Visibility = _fullscreen ? Visibility.Collapsed : Visibility.Visible;
        WindowStyle = _fullscreen ? WindowStyle.None : WindowStyle.SingleBorderWindow;
        ResizeMode = _fullscreen ? ResizeMode.NoResize : ResizeMode.CanResize;
        WindowState = _fullscreen ? WindowState.Maximized : _previousWindowState;
    }

    private async void Window_Closing(object? sender, CancelEventArgs e)
    {
        if (_canClose) return;
        e.Cancel = true;
        if (_closing || _driverWindow is { IsBusy: true }) return;
        _closing = true;
        _timer.Stop();
        UpdateButtons();
        // WPF applies the canceled Close before it permits a visibility change.
        await Task.Yield();
        Hide();
        try
        {
            await _operation;
            await ReleaseSessionAsync();
        }
        finally
        {
            try
            {
                if (_initialized) await Task.Run(NativeCore.im_shutdown);
            }
            finally
            {
                if (_ownsViewerGate) _viewerGate.ReleaseMutex();
                _viewerGate.Dispose();
                _canClose = true;
                Close();
            }
        }
    }
}
