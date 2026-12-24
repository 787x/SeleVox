using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using SeleVox.App;
using SeleVox.Core;

namespace SeleVox.Tests;

[Collection("WPF desktop")]
[Trait("Category", "Offline")]
public sealed class MainWindowLayoutTests
{
    [Fact]
    public Task NavigationSwitchesPagesUpdatesNoticeBannerAndSavesCrossPageOcrGpuPolicy() => OcrDesktopTests.RunSta(async () =>
    {
        var saved = new Settings(Provider: TtsProvider.MiMo) with
        {
            OcrEngine = OcrEngine.XiaomiCuda,
            XiaomiModelPath = @"C:\models\ocr.gguf",
            XiaomiProjectorPath = @"C:\models\mmproj.gguf",
            OcrGpuPolicy = OcrGpuPolicy.Ask
        };
        MainWindow? window = null;
        window = new(saved, updated => { saved = updated; window!.SetAutomaticSettings(updated); return null; },
            () => { }, () => { }, () => { }, () => Task.FromResult<string?>(null), () => { })
        {
            ReadOcrGpuMode = _ => Task.FromResult(GpuMode.Eco)
        };
        try
        {
            window.Show();
            for (var i = 0; i < 100 && ((ListBox)window.FindName("Outputs")).Items.Count == 0; ++i) await Task.Delay(10);

            var noticeBanner = (Border)window.FindName("NoticeBanner");
            Assert.Equal(Visibility.Collapsed, noticeBanner.Visibility);

            var pages = new (string Nav, string Page, string RenderName)[]
            {
                ("NavSpeech", "PageSpeech", "layout-speech"),
                ("NavAi", "PageAi", "layout-ai"),
                ("NavOcr", "PageOcr", "layout-ocr"),
                ("NavAudio", "PageAudio", "layout-audio"),
                ("NavAuto", "PageAuto", "layout-auto")
            };

            foreach (var (navName, pageName, renderName) in pages)
            {
                ((RadioButton)window.FindName(navName)).IsChecked = true;
                window.UpdateLayout();
                foreach (var (_, otherPage, _) in pages)
                {
                    var expected = otherPage == pageName ? Visibility.Visible : Visibility.Collapsed;
                    Assert.Equal(expected, ((ScrollViewer)window.FindName(otherPage)).Visibility);
                }
                OcrDesktopTests.RenderIfRequested(window, renderName);
            }

            // Switch to OCR page, wait for GPU policy selector to appear, change policy, then switch away before saving.
            ((RadioButton)window.FindName("NavOcr")).IsChecked = true;
            var gpuChoice = (ComboBox)window.FindName("OcrGpuPolicyChoice");
            for (var i = 0; i < 100 && gpuChoice.Visibility != Visibility.Visible; ++i) await Task.Delay(10);
            Assert.Equal(Visibility.Visible, gpuChoice.Visibility);
            gpuChoice.SelectedIndex = (int)OcrGpuPolicy.Automatic;

            ((RadioButton)window.FindName("NavSpeech")).IsChecked = true;
            window.UpdateLayout();
            AiWindowTests.Descendants<Button>(window).Single(b => b.Content as string == "保存设置")
                .RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));

            Assert.Equal(OcrGpuPolicy.Automatic, saved.OcrGpuPolicy);
            Assert.Equal(Visibility.Visible, noticeBanner.Visibility);
            Assert.Contains("设置已保存", ((TextBlock)window.FindName("Notice")).Text);

            // Narrow width render check (500px minimum width) and long CheckBox wrapping check.
            window.Width = 500;
            window.UpdateLayout();
            OcrDesktopTests.RenderIfRequested(window, "layout-narrow-500");

            ((RadioButton)window.FindName("NavAi")).IsChecked = true;
            window.UpdateLayout();
            var pageAi = (ScrollViewer)window.FindName("PageAi");
            var autoLlm = (CheckBox)window.FindName("AutomaticLlm");
            Assert.True(autoLlm.ActualWidth <= pageAi.ViewportWidth, $"AutomaticLlm width {autoLlm.ActualWidth} exceeded viewport {pageAi.ViewportWidth}");
            Assert.True(autoLlm.ActualHeight > 22, $"Expected AutomaticLlm CheckBox to wrap onto multiple lines at 500px width, actual height={autoLlm.ActualHeight}");

            window.SetNotice("");
            Assert.Equal(Visibility.Collapsed, noticeBanner.Visibility);
        }
        finally { window.Close(); }
    });
}
