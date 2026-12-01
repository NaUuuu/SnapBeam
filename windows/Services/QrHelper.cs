using System.IO;
using System.Windows.Media.Imaging;
using QRCoder;

namespace SnapBeam.Services;

public static class QrHelper
{
    public static BitmapSource? GeneratePairingQr(string ip, int port, string deviceName)
    {
        try
        {
            var payload = $"snapbeam://{ip}:{port}?name={Uri.EscapeDataString(deviceName)}";
            using var qrGenerator = new QRCodeGenerator();
            using var qrData = qrGenerator.CreateQrCode(payload, QRCodeGenerator.ECCLevel.M);
            var pngQr = new PngByteQRCode(qrData);
            var bytes = pngQr.GetGraphic(10, [15, 23, 42, 255], [255, 255, 255, 255], true);

            using var ms = new MemoryStream(bytes);
            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.StreamSource = ms;
            bmp.EndInit();
            bmp.Freeze();
            return bmp;
        }
        catch
        {
            return null;
        }
    }
}
