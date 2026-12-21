using Microsoft.UI.Xaml.Media.Imaging;
using QRCoder;
using Windows.Storage.Streams;

namespace AirBridge.Desktop.Services;

public static class QrCodeService
{
    /// <summary>Dark-on-white QR (always high contrast, whatever the app theme, so phones scan it reliably).</summary>
    public static async Task<BitmapImage> RenderAsync(string text)
    {
        using var gen = new QRCodeGenerator();
        using var data = gen.CreateQrCode(text, QRCodeGenerator.ECCLevel.M);
        var png = new PngByteQRCode(data).GetGraphic(16, [0x11, 0x11, 0x11], [0xFF, 0xFF, 0xFF], drawQuietZones: true);
        using var stream = new InMemoryRandomAccessStream();
        using (var writer = new DataWriter(stream.GetOutputStreamAt(0)))
        {
            writer.WriteBytes(png);
            await writer.StoreAsync();
            await writer.FlushAsync();
            writer.DetachStream();
        }
        stream.Seek(0);
        var bmp = new BitmapImage();
        await bmp.SetSourceAsync(stream);
        return bmp;
    }
}
