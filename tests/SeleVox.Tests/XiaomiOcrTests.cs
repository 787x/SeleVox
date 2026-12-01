using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Text.Json;
using SeleVox.App;
using SeleVox.Core;

namespace SeleVox.Tests;

[Trait("Category", "Offline")]
public sealed class XiaomiOcrTests
{
    [Theory]
    [InlineData(PixelFormat.Format24bppRgb, 4)]
    [InlineData(PixelFormat.Format24bppRgb, -4)]
    [InlineData(PixelFormat.Format32bppArgb, 4)]
    public void RgbConversionKeepsLogicalRowsAndSkipsPadding(PixelFormat format, int stride)
    {
        var buffer = Marshal.AllocHGlobal(8);
        try
        {
            var scan0 = stride < 0 ? buffer + 4 : buffer;
            Marshal.Copy(new byte[] { 3, 2, 1, 255 }, 0, scan0, 4);
            Marshal.Copy(new byte[] { 6, 5, 4, 255 }, 0, scan0 + stride, 4);
            using var image = new Bitmap(1, 2, stride, format, scan0);
            var rgb = OcrRgb24.FromBitmap(image);
            Assert.Equal((1, 2, 3), (rgb.Width, rgb.Height, rgb.Stride));
            Assert.Equal(new byte[] { 1, 2, 3, 4, 5, 6 }, rgb.Pixels);
        }
        finally { Marshal.FreeHGlobal(buffer); }
    }

    [Fact]
    public void OversizedImageRejectedBeforeConversion()
    {
        using var image = new Bitmap(8193, 1);
        Assert.Throws<UserFeedbackException>(() => OcrRgb24.FromBitmap(image));
    }

    [Fact]
    public void OldJsonUsesTesseractAndMissingFilesDoNotInvalidateSettings()
    {
        var old = JsonSerializer.Deserialize<Settings>("{\"Provider\":3}")!;
        Assert.Equal(OcrEngine.Tesseract, old.OcrEngine);
        var changed = old with { OcrEngine = OcrEngine.XiaomiCuda, XiaomiModelPath = @"Z:\模型 路径\语言.gguf", XiaomiProjectorPath = @"Y:\视觉.gguf" };
        var loaded = JsonSerializer.Deserialize<Settings>(JsonSerializer.Serialize(changed))!;
        Assert.True(loaded.IsValid);
        Assert.Equal(changed, loaded);
        Assert.Throws<UserFeedbackException>(() => OcrModels.From(loaded).Validate());
    }

    [Fact]
    public async Task DefaultRouteRecognizesWithoutLoadingCuda()
    {
        var xiaomi = new XiaomiOcr(() => throw new InvalidOperationException("CUDA was loaded for Tesseract."));
        var route = new ScreenOcr(new LocalOcr(), xiaomi);
        using var image = OcrTests.Fixture("SeleVox OCR 123", "Arial");
        try
        {
            var result = await route.RecognizeAsync(image, new Settings(OcrLanguage: OcrLanguage.English), default);
            Assert.Contains("OCR 123", result.Text);
        }
        finally { await xiaomi.ShutdownAsync(); }
    }

    [Theory]
    [InlineData(3, "语言")]
    [InlineData(5, "mmproj")]
    [InlineData(6, "CUDA")]
    [InlineData(7, "显存")]
    [InlineData(11, "预算")]
    [InlineData(13, "初始化失败")]
    public void ErrorsHaveActionableMessages(int code, string expected) =>
        Assert.Contains(expected, Assert.Throws<UserFeedbackException>(() => XiaomiOcr.CheckStatus(code)).Message);

    [Fact]
    public void NativeCancelledIsCancellation() =>
        Assert.Throws<OperationCanceledException>(() => XiaomiOcr.CheckStatus(8));

}
