using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Headroom.Core.Duplicates;

/// <summary>Imagem pequena em tons de cinza, já na orientação correta, mais o tamanho original (em pé).</summary>
public sealed record SmallImage(byte[] Gray, int Width, int Height, int OriginalWidth, int OriginalHeight);

/// <summary>
/// Decodifica imagens em tamanho reduzido com o WIC (o mesmo codec do Windows Explorer), por isso também lê os formatos
/// que o sistema tiver codec (WebP, HEIC). Só a imagem pequena (~160 px) vai para o hash: nada de manter a foto inteira
/// em memória. O custo por foto é dominado pela leitura/decodificação de entropia do JPEG (~70 a 130 ms para 12 a 24 MP
/// por thread, medido), por isso a busca decodifica em paralelo e guarda os hashes em cache. Seguro para chamar de várias threads.
/// </summary>
public static class ImageDecoder
{
    /// <summary>Lado maior (em pixels) da imagem pequena usada para o hash.</summary>
    public const int ThumbnailSide = 160;

    /// <summary>
    /// Decodifica <paramref name="path"/> reduzida ao lado maior de <paramref name="side"/> px.
    /// Devolve null se o arquivo não for legível como imagem.
    /// </summary>
    public static SmallImage? DecodeGray(string path, int side = ThumbnailSide)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete, bufferSize: 64 * 1024, FileOptions.SequentialScan);
            var decoder = BitmapDecoder.Create(stream,
                BitmapCreateOptions.IgnoreColorProfile | BitmapCreateOptions.IgnoreImageCache, BitmapCacheOption.None);
            if (decoder.Frames.Count == 0)
            {
                return null;
            }

            var frame = decoder.Frames[0];
            int w = frame.PixelWidth;
            int h = frame.PixelHeight;
            if (w < 2 || h < 2)
            {
                return null;
            }

            int orientation = ReadOrientation(decoder, frame);

            BitmapSource source = frame;
            double scale = Math.Min(1.0, side / (double)Math.Max(w, h));
            if (scale < 1.0)
            {
                source = new TransformedBitmap(frame, new ScaleTransform(scale, scale));
            }

            // Gray8 direto do WIC: o conversor cuida de CMYK/16 bits/alfa (transparência sobre preto, igual para todas as cópias).
            var gray = new FormatConvertedBitmap(source, PixelFormats.Gray8, null, 0);
            int gw = gray.PixelWidth;
            int gh = gray.PixelHeight;
            var pixels = new byte[gw * gh];
            gray.CopyPixels(pixels, gw, 0);

            var (oriented, ow, oh) = ImageHash.ApplyOrientation(pixels, gw, gh, orientation);
            bool swapped = orientation is >= 5 and <= 8;
            return new SmallImage(oriented, ow, oh, swapped ? h : w, swapped ? w : h);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Arquivo corrompido, formato sem codec, em uso, sem permissão, muito grande...: é só "não legível".
            return null;
        }
    }

    /// <summary>
    /// Miniatura para exibir: decodificada já reduzida ao lado maior de <paramref name="side"/> px, com a orientação EXIF
    /// aplicada, totalmente carregada e congelada (pode ser criada fora da thread da interface e usada nela).
    /// Devolve null se o arquivo não for legível. Nunca decodifica a foto inteira em tamanho original.
    /// </summary>
    public static BitmapSource? LoadThumbnail(string path, int side = 240)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete, bufferSize: 64 * 1024, FileOptions.SequentialScan);
            var decoder = BitmapDecoder.Create(stream,
                BitmapCreateOptions.IgnoreColorProfile | BitmapCreateOptions.IgnoreImageCache, BitmapCacheOption.None);
            if (decoder.Frames.Count == 0)
            {
                return null;
            }

            var frame = decoder.Frames[0];
            int orientation = ReadOrientation(decoder, frame);
            double scale = Math.Min(1.0, side / (double)Math.Max(frame.PixelWidth, frame.PixelHeight));

            var transforms = new TransformGroup();
            if (scale < 1.0)
            {
                transforms.Children.Add(new ScaleTransform(scale, scale));
            }

            switch (orientation)
            {
                case 2: transforms.Children.Add(new ScaleTransform(-1, 1)); break;
                case 3: transforms.Children.Add(new RotateTransform(180)); break;
                case 4: transforms.Children.Add(new ScaleTransform(1, -1)); break;
                case 5: transforms.Children.Add(new ScaleTransform(-1, 1)); transforms.Children.Add(new RotateTransform(270)); break;
                case 6: transforms.Children.Add(new RotateTransform(90)); break;
                case 7: transforms.Children.Add(new ScaleTransform(-1, 1)); transforms.Children.Add(new RotateTransform(90)); break;
                case 8: transforms.Children.Add(new RotateTransform(270)); break;
            }

            BitmapSource source = transforms.Children.Count > 0 ? new TransformedBitmap(frame, transforms) : frame;

            // CachedBitmap lê tudo agora (com o arquivo ainda aberto) e solta o fluxo; depois é só congelar.
            var cached = new CachedBitmap(source, BitmapCreateOptions.None, BitmapCacheOption.OnLoad);
            cached.Freeze();
            return cached;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return null;
        }
    }

    /// <summary>Calcula o hash perceptual de um arquivo. Null se ilegível ou liso demais.</summary>
    public static (ImageHash? Hash, int Width, int Height, bool Readable) Compute(string path)
    {
        var image = DecodeGray(path);
        if (image is null)
        {
            return (null, 0, 0, false);
        }

        return (ImageHash.FromGray(image.Gray, image.Width, image.Height), image.OriginalWidth, image.OriginalHeight, true);
    }

    private static int ReadOrientation(BitmapDecoder decoder, BitmapFrame frame)
    {
        // PNG/BMP/GIF não têm orientação EXIF: evita a exceção de consulta nesses formatos.
        if (decoder is PngBitmapDecoder or BmpBitmapDecoder or GifBitmapDecoder)
        {
            return 1;
        }

        try
        {
            if (frame.Metadata is BitmapMetadata metadata)
            {
                string query = decoder is JpegBitmapDecoder ? "/app1/ifd/{ushort=274}" : "System.Photo.Orientation";
                if (metadata.ContainsQuery(query) && metadata.GetQuery(query) is ushort value)
                {
                    return value;
                }
            }
        }
        catch (Exception ex) when (ex is NotSupportedException or InvalidOperationException or ArgumentException
                                       or System.Runtime.InteropServices.COMException)
        {
        }

        return 1;
    }
}
