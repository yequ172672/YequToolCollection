using QRCoder;

namespace YequToolCollection.Features.Clipboard.Infrastructure;

public sealed record LanPairingQr(IReadOnlyList<IReadOnlyList<bool>> Matrix, string Svg, byte[] Png)
{
    internal static LanPairingQr Generate(Uri payload, int pixelsPerModule)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(pixelsPerModule, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(pixelsPerModule, 20);
        using var data = QRCodeGenerator.GenerateQrCode(payload.AbsoluteUri, QRCodeGenerator.ECCLevel.M);
        var rows = data.ModuleMatrix.Select(row =>
        {
            var modules = new bool[row.Length];
            row.CopyTo(modules, 0);
            return (IReadOnlyList<bool>)Array.AsReadOnly(modules);
        }).ToArray();
        using var svg = new SvgQRCode(data);
        using var png = new PngByteQRCode(data);
        return new(Array.AsReadOnly(rows), svg.GetGraphic(pixelsPerModule), png.GetGraphic(pixelsPerModule));
    }
}
