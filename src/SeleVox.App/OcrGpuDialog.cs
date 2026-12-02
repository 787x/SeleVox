using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;

namespace SeleVox.App;

internal static class OcrGpuDialog
{
    internal static Task<OcrGpuConsent> ShowAsync(Window? owner, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var done = new TaskCompletionSource<OcrGpuConsent>(TaskCreationOptions.RunContinuationsAsynchronously);
        var dialog = new Window
        {
            Title = "需要启用 NVIDIA 独显", Width = 445, SizeToContent = SizeToContent.Height,
            ResizeMode = ResizeMode.NoResize, ShowInTaskbar = false, WindowStartupLocation = WindowStartupLocation.CenterScreen
        };
        if (owner?.IsVisible == true)
        {
            dialog.Owner = owner;
            dialog.WindowStartupLocation = WindowStartupLocation.CenterOwner;
        }
        var panel = new StackPanel { Margin = new Thickness(22) };
        panel.Children.Add(new TextBlock
        {
            Text = "当前电脑处于集显（Eco）模式，Xiaomi CUDA OCR 无法使用。是否切换到标准（Standard）模式，并继续本次操作？\n\n切换可能增加耗电或造成短暂闪屏，完成 OCR 后不会自动关闭独显。",
            TextWrapping = TextWrapping.Wrap
        });
        var remember = new CheckBox { Content = "以后需要 CUDA 时自动切换", Margin = new Thickness(0, 16, 0, 14) };
        panel.Children.Add(remember);
        var buttons = new StackPanel { Orientation = System.Windows.Controls.Orientation.Horizontal, HorizontalAlignment = System.Windows.HorizontalAlignment.Right };
        var cancel = new Button { Content = "取消本次操作", Padding = new Thickness(10, 4, 10, 4) };
        var proceed = new Button { Content = "切换并继续", Padding = cancel.Padding, Margin = new Thickness(8, 0, 0, 0) };
        var consent = OcrGpuConsent.Cancel;
        dialog.PreviewKeyDown += (_, e) =>
        {
            if (e.Key == System.Windows.Input.Key.Escape) dialog.Close();
        };
        cancel.Click += (_, _) => dialog.Close();
        proceed.Click += (_, _) =>
        {
            if (!token.IsCancellationRequested)
                consent = remember.IsChecked == true ? OcrGpuConsent.Remember : OcrGpuConsent.Continue;
            dialog.Close();
        };
        buttons.Children.Add(cancel);
        buttons.Children.Add(proceed);
        panel.Children.Add(buttons);
        dialog.Content = panel;
        var registration = token.Register(() =>
        {
            // Release the OCR gate even if WPF is already shutting down.
            done.TrySetCanceled(token);
            _ = dialog.Dispatcher.InvokeAsync(() =>
            {
                if (dialog.IsVisible) dialog.Close();
            });
        });
        dialog.Closed += (_, _) =>
        {
            registration.Dispose();
            done.TrySetResult(consent);
        };
        dialog.Show();
        cancel.Focus();
        return done.Task;
    }
}

internal sealed class OcrProgressWindow(Dispatcher dispatcher, CancellationToken token, Action cancel) : IDisposable
{
    private Window? window;
    private TextBlock? message;
    private bool disposed;

    internal void Report(string text) => _ = dispatcher.InvokeAsync(() =>
    {
        if (disposed || token.IsCancellationRequested) return;
        if (window is null)
        {
            message = new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 12) };
            var panel = new StackPanel { Margin = new Thickness(16) };
            panel.Children.Add(message);
            var button = new Button { Content = "取消 OCR", HorizontalAlignment = System.Windows.HorizontalAlignment.Right, Padding = new Thickness(9, 3, 9, 3) };
            button.Click += (_, _) => window?.Close();
            panel.Children.Add(button);
            window = new Window
            {
                Title = "SeleVox · 屏幕 OCR", Width = 345, SizeToContent = SizeToContent.Height,
                Content = panel, ResizeMode = ResizeMode.NoResize, ShowInTaskbar = false, ShowActivated = false,
                WindowStartupLocation = WindowStartupLocation.CenterScreen
            };
            window.Closed += (_, _) =>
            {
                window = null;
                if (!disposed && !token.IsCancellationRequested) cancel();
            };
            message.Text = text;
            window.Show();
        }
        else message!.Text = text;
    });

    public void Dispose()
    {
        disposed = true;
        window?.Close();
    }
}
