using System.Numerics;

namespace Headroom.Core.Duplicates;

/// <summary>
/// "Impressão digital" perceptual de uma imagem: dHash (gradiente horizontal numa grade 9×8, 64 bits) e
/// aHash (brilho acima ou abaixo da média numa grade 8×8, 64 bits). Imagens parecidas têm poucos bits diferentes
/// (distância de Hamming pequena), mesmo se redimensionadas, recomprimidas ou levemente editadas.
/// </summary>
public readonly record struct ImageHash(ulong DHash, ulong AHash)
{
    /// <summary>Bits diferentes entre os dHash (0 a 64).</summary>
    public int DistanceTo(ImageHash other) => BitOperations.PopCount(DHash ^ other.DHash);

    /// <summary>Bits diferentes entre os aHash (0 a 64).</summary>
    public int AverageDistanceTo(ImageHash other) => BitOperations.PopCount(AHash ^ other.AHash);

    /// <summary>
    /// Amplitude mínima (0 a 255) da grade reduzida abaixo da qual a imagem é considerada lisa demais
    /// (tela preta, fundo branco): o hash dela não tem informação e casaria com qualquer outra imagem lisa.
    /// </summary>
    internal const double MinimumContrast = 6;

    /// <summary>
    /// Calcula o hash a partir de pixels em tons de cinza (uma imagem pequena, de ~160 px no lado maior).
    /// Devolve null se a imagem for lisa demais para ter um hash confiável.
    /// </summary>
    public static ImageHash? FromGray(ReadOnlySpan<byte> pixels, int width, int height)
    {
        if (width < 2 || height < 2 || pixels.Length < width * height)
        {
            return null;
        }

        var grid = Resample(pixels, width, height, 9, 8);
        double min = double.MaxValue;
        double max = double.MinValue;
        foreach (double v in grid)
        {
            min = Math.Min(min, v);
            max = Math.Max(max, v);
        }

        if (max - min < MinimumContrast)
        {
            return null;
        }

        ulong d = 0;
        for (int y = 0; y < 8; y++)
        {
            for (int x = 0; x < 8; x++)
            {
                d <<= 1;
                if (grid[y * 9 + x] < grid[y * 9 + x + 1])
                {
                    d |= 1;
                }
            }
        }

        var small = Resample(pixels, width, height, 8, 8);
        double mean = small.Average();
        ulong a = 0;
        foreach (double v in small)
        {
            a <<= 1;
            if (v > mean)
            {
                a |= 1;
            }
        }

        return new ImageHash(d, a);
    }

    /// <summary>Reduz para cols×rows pela média da área coberta por cada célula (com cobertura fracionária nas bordas).</summary>
    private static double[] Resample(ReadOnlySpan<byte> src, int width, int height, int cols, int rows)
    {
        var xs = Weights(width, cols);
        var ys = Weights(height, rows);
        var result = new double[cols * rows];
        for (int cy = 0; cy < rows; cy++)
        {
            for (int cx = 0; cx < cols; cx++)
            {
                double sum = 0;
                double total = 0;
                foreach (var (py, wy) in ys[cy])
                {
                    int row = py * width;
                    foreach (var (px, wx) in xs[cx])
                    {
                        double w = wx * wy;
                        sum += src[row + px] * w;
                        total += w;
                    }
                }

                result[cy * cols + cx] = total > 0 ? sum / total : 0;
            }
        }

        return result;
    }

    private static (int Index, double Weight)[][] Weights(int size, int cells)
    {
        var result = new (int, double)[cells][];
        for (int c = 0; c < cells; c++)
        {
            double start = c * (double)size / cells;
            double end = (c + 1) * (double)size / cells;
            int first = (int)Math.Floor(start);
            int last = Math.Min(size - 1, (int)Math.Ceiling(end) - 1);
            var list = new List<(int, double)>();
            for (int p = first; p <= last; p++)
            {
                double overlap = Math.Min(end, p + 1) - Math.Max(start, p);
                if (overlap > 0)
                {
                    list.Add((p, overlap));
                }
            }

            result[c] = list.ToArray();
        }

        return result;
    }

    /// <summary>
    /// Aplica a orientação EXIF (1 a 8) a uma imagem em tons de cinza e devolve a imagem "em pé", com as
    /// dimensões possivelmente trocadas. Orientação 1 (ou inválida) devolve a própria imagem.
    /// </summary>
    internal static (byte[] Pixels, int Width, int Height) ApplyOrientation(byte[] pixels, int width, int height, int orientation)
    {
        if (orientation is < 2 or > 8)
        {
            return (pixels, width, height);
        }

        bool swap = orientation >= 5;
        int newW = swap ? height : width;
        int newH = swap ? width : height;
        var result = new byte[newW * newH];
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                (int nx, int ny) = orientation switch
                {
                    2 => (width - 1 - x, y),
                    3 => (width - 1 - x, height - 1 - y),
                    4 => (x, height - 1 - y),
                    5 => (y, x),
                    6 => (height - 1 - y, x),
                    7 => (height - 1 - y, width - 1 - x),
                    _ => (y, width - 1 - x),
                };
                result[ny * newW + nx] = pixels[y * width + x];
            }
        }

        return (result, newW, newH);
    }
}
