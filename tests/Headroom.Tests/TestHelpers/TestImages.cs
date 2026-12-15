using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Reflection;

namespace Headroom.Tests.TestHelpers;

/// <summary>Gera imagens de teste (cenas sintéticas e suas variações) com System.Drawing. Nunca toca em fotos reais.</summary>
public static class TestImages
{
    /// <summary>Cena determinística: fundo em degradê com formas coloridas. Sementes diferentes dão cenas bem diferentes.</summary>
    public static Bitmap Scene(int seed, int width = 1200, int height = 800)
    {
        var random = new Random(seed);
        var bitmap = new Bitmap(width, height);
        using var g = Graphics.FromImage(bitmap);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        using (var brush = new LinearGradientBrush(new Rectangle(0, 0, width, height),
                   Color.FromArgb(random.Next(256), random.Next(256), random.Next(256)),
                   Color.FromArgb(random.Next(256), random.Next(256), random.Next(256)), random.Next(360)))
        {
            g.FillRectangle(brush, 0, 0, width, height);
        }

        for (int i = 0; i < 12; i++)
        {
            using var shape = new SolidBrush(Color.FromArgb(200, random.Next(256), random.Next(256), random.Next(256)));
            int w = random.Next(width / 8, width / 2);
            int h = random.Next(height / 8, height / 2);
            int x = random.Next(width - w);
            int y = random.Next(height - h);
            if (random.Next(2) == 0)
            {
                g.FillEllipse(shape, x, y, w, h);
            }
            else
            {
                g.FillRectangle(shape, x, y, w, h);
            }
        }

        return bitmap;
    }

    public static Bitmap Resize(Bitmap source, int width, int height)
    {
        var result = new Bitmap(width, height);
        using var g = Graphics.FromImage(result);
        g.InterpolationMode = InterpolationMode.HighQualityBicubic;
        g.DrawImage(source, 0, 0, width, height);
        return result;
    }

    /// <summary>Multiplica os canais por <paramref name="gain"/> e soma <paramref name="offset"/> (0 a 1).</summary>
    public static Bitmap Adjust(Bitmap source, float gain, float offset)
    {
        var result = new Bitmap(source.Width, source.Height);
        using var g = Graphics.FromImage(result);
        var matrix = new ColorMatrix(new[]
        {
            new[] { gain, 0, 0, 0, 0f },
            new[] { 0, gain, 0, 0, 0f },
            new[] { 0, 0, gain, 0, 0f },
            new[] { 0, 0, 0, 1f, 0f },
            new[] { offset, offset, offset, 0, 1f },
        });
        using var attributes = new ImageAttributes();
        attributes.SetColorMatrix(matrix);
        g.DrawImage(source, new Rectangle(0, 0, source.Width, source.Height), 0, 0, source.Width, source.Height,
            GraphicsUnit.Pixel, attributes);
        return result;
    }

    /// <summary>Corta uma margem proporcional (fração do tamanho) mantendo o centro.</summary>
    public static Bitmap Crop(Bitmap source, double fraction)
    {
        int w = (int)(source.Width * (1 - fraction));
        int h = (int)(source.Height * (1 - fraction));
        var result = new Bitmap(w, h);
        using var g = Graphics.FromImage(result);
        g.DrawImage(source, new Rectangle(0, 0, w, h), (source.Width - w) / 2, (source.Height - h) / 2, w, h, GraphicsUnit.Pixel);
        return result;
    }

    public static string SaveJpeg(Bitmap bitmap, string path, long quality = 90, int? exifOrientation = null)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        if (exifOrientation is { } orientation)
        {
            // PropertyItem não tem construtor público.
            var item = (PropertyItem)Activator.CreateInstance(typeof(PropertyItem), BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Public, null, null, null)!;
            item.Id = 0x0112;
            item.Type = 3;
            item.Len = 2;
            item.Value = BitConverter.GetBytes((ushort)orientation);
            bitmap.SetPropertyItem(item);
        }

        var encoder = ImageCodecInfo.GetImageEncoders().First(e => e.MimeType == "image/jpeg");
        using var parameters = new EncoderParameters(1);
        parameters.Param[0] = new EncoderParameter(System.Drawing.Imaging.Encoder.Quality, quality);
        bitmap.Save(path, encoder, parameters);
        return path;
    }

    public static string SavePng(Bitmap bitmap, string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        bitmap.Save(path, ImageFormat.Png);
        return path;
    }
}
