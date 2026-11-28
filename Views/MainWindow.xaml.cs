using Microsoft.Win32;
using OpenRdpGuard.Models;
using OpenRdpGuard.ViewModels;
using System;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using WpfListBox = System.Windows.Controls.ListBox;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;

namespace OpenRdpGuard.Views
{
    public partial class MainWindow : Window
    {
        public const double DefaultWidth = 1000;
        public const double DefaultHeight = 650;
        private const int WmGetMinMaxInfo = 0x0024;
        private const uint MonitorDefaultToNearest = 0x00000002;
        private bool _hasInitializedNavigation;

        public MainWindow(MainWindowViewModel vm)
        {
            InitializeComponent();
            DataContext = vm;
            Loaded += OnLoaded;
            SystemEvents.DisplaySettingsChanged += OnDisplaySettingsChanged;
        }

        protected override void OnSourceInitialized(EventArgs e)
        {
            base.OnSourceInitialized(e);
            if (PresentationSource.FromVisual(this) is HwndSource hwndSource)
            {
                hwndSource.AddHook(WndProc);
            }
        }

        protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
        {
            base.OnDpiChanged(oldDpi, newDpi);
            EnsureNormalWindowBounds();
        }

        protected override void OnClosed(EventArgs e)
        {
            SystemEvents.DisplaySettingsChanged -= OnDisplaySettingsChanged;
            base.OnClosed(e);
        }

        private void OnDisplaySettingsChanged(object? sender, EventArgs e)
        {
            Dispatcher.BeginInvoke(new Action(() => EnsureNormalWindowBounds()));
        }

        public void EnsureNormalWindowBounds(bool forceDefaultSize = false, bool centerOnScreen = false)
        {
            var workArea = SystemParameters.WorkArea;
            if (workArea.Width <= 0 || workArea.Height <= 0)
            {
                return;
            }

            if (WindowState == WindowState.Minimized)
            {
                WindowState = WindowState.Normal;
            }

            if (WindowState == WindowState.Normal)
            {
                var maxFitWidth = Math.Max(320, workArea.Width - 24);
                var maxFitHeight = Math.Max(240, workArea.Height - 24);
                var minAllowedWidth = Math.Min(MinWidth, maxFitWidth);
                var minAllowedHeight = Math.Min(MinHeight, maxFitHeight);
                var targetWidth = Math.Min(DefaultWidth, maxFitWidth);
                var targetHeight = Math.Min(DefaultHeight, maxFitHeight);

                var isSizeAbnormal =
                    double.IsNaN(Width) || double.IsInfinity(Width) || Width < minAllowedWidth || Width > workArea.Width ||
                    double.IsNaN(Height) || double.IsInfinity(Height) || Height < minAllowedHeight || Height > workArea.Height ||
                    (IsLoaded && (ActualWidth < minAllowedWidth - 2 || ActualHeight < minAllowedHeight - 2));

                if (forceDefaultSize || isSizeAbnormal)
                {
                    Width = targetWidth;
                    Height = targetHeight;
                }

                var currentWidth = double.IsNaN(Width) ? targetWidth : Width;
                var currentHeight = double.IsNaN(Height) ? targetHeight : Height;
                var isPositionAbnormal =
                    double.IsNaN(Left) || double.IsInfinity(Left) ||
                    double.IsNaN(Top) || double.IsInfinity(Top) ||
                    Left + currentWidth < workArea.Left + 80 ||
                    Left > workArea.Right - 80 ||
                    Top < workArea.Top ||
                    Top > workArea.Bottom - 80;

                if (centerOnScreen || isPositionAbnormal)
                {
                    Left = workArea.Left + Math.Max(0, (workArea.Width - currentWidth) / 2);
                    Top = workArea.Top + Math.Max(0, (workArea.Height - currentHeight) / 2);
                }
            }

            InvalidateMeasure();
            InvalidateArrange();
            UpdateLayout();
        }

        private void OnLoaded(object sender, RoutedEventArgs e)
        {
            EnsureNormalWindowBounds();

            if (_hasInitializedNavigation)
            {
                return;
            }

            _hasInitializedNavigation = true;

            // Ensure all function lists show the same initial selection.
            var lists = new[] { FunctionList };
            NavigationItem? firstItem = null;
            foreach (var list in lists)
            {
                if (list != null && list.Items.Count > 0)
                {
                    list.SelectedIndex = 0;
                    firstItem ??= list.SelectedItem as NavigationItem;
                }
            }

            if (firstItem != null)
            {
                NavigateTo(firstItem.PageType);
            }
        }

        private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
        {
            if (msg == WmGetMinMaxInfo)
            {
                WmGetMinMaxInfoHandler(hwnd, lParam);
                handled = true;
            }

            return IntPtr.Zero;
        }

        private void WmGetMinMaxInfoHandler(IntPtr hwnd, IntPtr lParam)
        {
            var mmi = Marshal.PtrToStructure<MINMAXINFO>(lParam);
            var monitor = MonitorFromWindow(hwnd, MonitorDefaultToNearest);
            if (monitor != IntPtr.Zero)
            {
                var monitorInfo = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
                if (GetMonitorInfo(monitor, ref monitorInfo))
                {
                    var workArea = monitorInfo.rcWork;
                    var monitorArea = monitorInfo.rcMonitor;
                    mmi.ptMaxPosition.x = Math.Abs(workArea.left - monitorArea.left);
                    mmi.ptMaxPosition.y = Math.Abs(workArea.top - monitorArea.top);
                    mmi.ptMaxSize.x = Math.Abs(workArea.right - workArea.left);
                    mmi.ptMaxSize.y = Math.Abs(workArea.bottom - workArea.top);

                    var dpi = VisualTreeHelper.GetDpi(this);
                    var minTrackWidth = (int)Math.Round(MinWidth * dpi.DpiScaleX);
                    var minTrackHeight = (int)Math.Round(MinHeight * dpi.DpiScaleY);
                    mmi.ptMinTrackSize.x = Math.Min(minTrackWidth, mmi.ptMaxSize.x);
                    mmi.ptMinTrackSize.y = Math.Min(minTrackHeight, mmi.ptMaxSize.y);
                }
            }

            Marshal.StructureToPtr(mmi, lParam, true);
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct POINT
        {
            public int x;
            public int y;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct MINMAXINFO
        {
            public POINT ptReserved;
            public POINT ptMaxSize;
            public POINT ptMaxPosition;
            public POINT ptMinTrackSize;
            public POINT ptMaxTrackSize;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct RECT
        {
            public int left;
            public int top;
            public int right;
            public int bottom;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct MONITORINFO
        {
            public int cbSize;
            public RECT rcMonitor;
            public RECT rcWork;
            public uint dwFlags;
        }

        [DllImport("user32.dll")]
        private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint dwFlags);

        [DllImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetMonitorInfo(IntPtr hMonitor, ref MONITORINFO lpmi);

        private void FunctionList_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (sender is ListBox list && list.SelectedItem is NavigationItem item)
            {
                ClearOtherLists(list, SettingsList);
                NavigateTo(item.PageType);
            }
        }

        private void SettingsList_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (sender is ListBox list && list.SelectedItem is NavigationItem item)
            {
                ClearOtherLists(list, FunctionList);
                NavigateTo(item.PageType);
            }
        }

        private void NavigateTo(Type pageType)
        {
            var page = App.Services.GetService(pageType) as Page;
            if (page != null)
            {
                ContentFrame.Navigate(page);
            }
        }

        private static void ClearOtherLists(WpfListBox active, params WpfListBox?[] lists)
        {
            foreach (var list in lists)
            {
                if (list != null && !ReferenceEquals(list, active))
                {
                    list.SelectedItem = null;
                }
            }
        }

        private void TitleBar_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            if (e.ClickCount == 2)
            {
                if (WindowState == WindowState.Maximized)
                {
                    SystemCommands.RestoreWindow(this);
                }
                else
                {
                    SystemCommands.MaximizeWindow(this);
                }
                return;
            }

            DragMove();
        }

        private void MinimizeButton_Click(object sender, RoutedEventArgs e)
        {
            SystemCommands.MinimizeWindow(this);
        }

        private void MaximizeButton_Click(object sender, RoutedEventArgs e)
        {
            if (WindowState == WindowState.Maximized)
            {
                SystemCommands.RestoreWindow(this);
            }
            else
            {
                SystemCommands.MaximizeWindow(this);
            }
        }

        private void CloseButton_Click(object sender, RoutedEventArgs e)
        {
            SystemCommands.CloseWindow(this);
        }
    }
}
