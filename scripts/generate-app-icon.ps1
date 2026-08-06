param(
    [string]$OutputPath = (Join-Path $PSScriptRoot '..\src\Lcsc2Ad.App\Assets\Crdito.ico'),
    [string]$PreviewPath = (Join-Path $env:TEMP 'crdito-taskbar-icon-preview.png')
)

$ErrorActionPreference = 'Stop'

Add-Type -AssemblyName System.Drawing
Add-Type -TypeDefinition @'
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;

public static class CrditoTaskbarIcon
{
    private static readonly int[] IconSizes = { 16, 24, 32, 48, 64, 128, 256 };

    public static void Write(string outputPath, string previewPath)
    {
        var images = new List<byte[]>();
        foreach (var size in IconSizes)
        {
            using (var image = Render(size))
            using (var stream = new MemoryStream())
            {
                image.Save(stream, ImageFormat.Png);
                images.Add(stream.ToArray());

                if (size == 256)
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(previewPath));
                    image.Save(previewPath, ImageFormat.Png);
                }
            }
        }

        Directory.CreateDirectory(Path.GetDirectoryName(outputPath));
        using (var stream = File.Create(outputPath))
        using (var writer = new BinaryWriter(stream))
        {
            writer.Write((ushort)0);
            writer.Write((ushort)1);
            writer.Write((ushort)images.Count);

            var imageOffset = 6 + images.Count * 16;
            for (var index = 0; index < images.Count; index++)
            {
                var size = IconSizes[index];
                writer.Write((byte)(size == 256 ? 0 : size));
                writer.Write((byte)(size == 256 ? 0 : size));
                writer.Write((byte)0);
                writer.Write((byte)0);
                writer.Write((ushort)1);
                writer.Write((ushort)32);
                writer.Write(images[index].Length);
                writer.Write(imageOffset);
                imageOffset += images[index].Length;
            }

            foreach (var image in images)
            {
                writer.Write(image);
            }
        }
    }

    private static Bitmap Render(int size)
    {
        var renderSize = Math.Max(256, size * 4);
        using (var highResolution = new Bitmap(renderSize, renderSize, PixelFormat.Format32bppPArgb))
        using (var graphics = Graphics.FromImage(highResolution))
        {
            graphics.Clear(Color.Transparent);
            graphics.SmoothingMode = SmoothingMode.AntiAlias;
            graphics.PixelOffsetMode = PixelOffsetMode.HighQuality;
            graphics.ScaleTransform(renderSize / 256f, renderSize / 256f);

            using (var background = RoundedRectangle(new RectangleF(4, 4, 248, 248), 60f))
            using (var backgroundBrush = new SolidBrush(Color.FromArgb(31, 59, 80)))
            using (var border = new Pen(Color.FromArgb(89, 144, 177), 3f))
            using (var symbol = SymbolPath())
            using (var symbolTransform = new Matrix(1.15f, 0, 0, 1.15f, -3.7f, -19.2f))
            using (var symbolPen = new Pen(Color.FromArgb(242, 247, 250), 31.05f))
            using (var accent = new SolidBrush(Color.FromArgb(101, 196, 240)))
            {
                graphics.FillPath(backgroundBrush, background);
                graphics.DrawPath(border, background);

                symbolPen.StartCap = LineCap.Round;
                symbolPen.EndCap = LineCap.Round;
                symbol.Transform(symbolTransform);
                graphics.DrawPath(symbolPen, symbol);
                graphics.FillEllipse(accent, 172.25f, 110.75f, 34.5f, 34.5f);
            }

            var result = new Bitmap(size, size, PixelFormat.Format32bppPArgb);
            using (var resultGraphics = Graphics.FromImage(result))
            {
                resultGraphics.Clear(Color.Transparent);
                resultGraphics.InterpolationMode = InterpolationMode.HighQualityBicubic;
                resultGraphics.PixelOffsetMode = PixelOffsetMode.HighQuality;
                resultGraphics.DrawImage(highResolution, new Rectangle(0, 0, size, size));
            }

            return result;
        }
    }

    private static GraphicsPath SymbolPath()
    {
        var path = new GraphicsPath();
        path.AddBezier(new PointF(174, 77), new PointF(159, 63), new PointF(140, 56), new PointF(119, 56));
        path.AddBezier(new PointF(119, 56), new PointF(80, 56), new PointF(51, 87), new PointF(51, 128));
        path.AddBezier(new PointF(51, 128), new PointF(51, 169), new PointF(80, 200), new PointF(119, 200));
        path.AddBezier(new PointF(119, 200), new PointF(140, 200), new PointF(159, 193), new PointF(174, 179));
        return path;
    }

    private static GraphicsPath RoundedRectangle(RectangleF rectangle, float radius)
    {
        var diameter = radius * 2;
        var path = new GraphicsPath();
        path.AddArc(rectangle.X, rectangle.Y, diameter, diameter, 180, 90);
        path.AddArc(rectangle.Right - diameter, rectangle.Y, diameter, diameter, 270, 90);
        path.AddArc(rectangle.Right - diameter, rectangle.Bottom - diameter, diameter, diameter, 0, 90);
        path.AddArc(rectangle.X, rectangle.Bottom - diameter, diameter, diameter, 90, 90);
        path.CloseFigure();
        return path;
    }
}
'@ -ReferencedAssemblies @([System.Drawing.Bitmap].Assembly.Location)

[CrditoTaskbarIcon]::Write(
    [IO.Path]::GetFullPath($OutputPath),
    [IO.Path]::GetFullPath($PreviewPath))

Get-Item -LiteralPath $OutputPath, $PreviewPath | Select-Object FullName, Length, LastWriteTime
