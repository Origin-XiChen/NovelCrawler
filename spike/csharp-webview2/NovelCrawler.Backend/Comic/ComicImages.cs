using SkiaSharp;

namespace NovelCrawler.Backend.Comic;

/// <summary>漫画图处理：PDF 质量档位缩放/重编码，对齐 novel/comic.py 的 _shrink_image 语义。</summary>
public static class ComicImages
{
    private static (int MaxEdge, int Quality)? QualitySpec(string quality) => quality switch
    {
        "original" => null,
        "hq" => (2000, 80),
        "eco" => (1600, 70),
        _ => (2000, 80),
    };

    public static byte[] Shrink(byte[] data, string quality)
    {
        var spec = QualitySpec(quality);
        if (spec is null || data.Length == 0) return data;
        var (maxEdge, qualityValue) = spec.Value;
        try
        {
            using var stream = new MemoryStream(data);
            using var bitmap = SKBitmap.Decode(stream);
            if (bitmap is null) return data;
            var isJpeg = data.Length > 2 && data[0] == 0xFF && data[1] == 0xD8;
            if (bitmap.Width <= maxEdge && bitmap.Height <= maxEdge && isJpeg) return data;

            var (width, height) = Fit(bitmap.Width, bitmap.Height, maxEdge);
            using var output = new SKBitmap(new SKImageInfo(width, height, SKColorType.Rgba8888,
                SKAlphaType.Premul));
            using (var canvas = new SKCanvas(output))
            {
                canvas.Clear(SKColors.White);
                using var image = SKImage.FromBitmap(bitmap);
                using var paint = new SKPaint { IsAntialias = true };
                canvas.DrawImage(image, SKRect.Create(width, height),
                    new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear), paint);
            }
            using var encoded = SKImage.FromBitmap(output)
                .Encode(SKEncodedImageFormat.Jpeg, qualityValue);
            return encoded?.ToArray() ?? data;
        }
        catch (Exception)
        {
            return data;
        }
    }

    /// <summary>等比缩到长边上限（PIL thumbnail 的截断取整方式）。</summary>
    private static (int Width, int Height) Fit(int width, int height, int maxEdge)
    {
        if (width <= maxEdge && height <= maxEdge) return (width, height);
        if (width >= height)
        {
            var targetWidth = maxEdge;
            var targetHeight = Math.Max(1, (int)((long)height * maxEdge / width));
            return (targetWidth, targetHeight);
        }
        else
        {
            var targetHeight = maxEdge;
            var targetWidth = Math.Max(1, (int)((long)width * maxEdge / height));
            return (targetWidth, targetHeight);
        }
    }

    /// <summary>读取 JPEG 宽高（SOF 标记）；失败返回 null。</summary>
    public static (int Width, int Height)? JpegSize(byte[] data)
    {
        if (data.Length < 4 || data[0] != 0xFF || data[1] != 0xD8) return null;
        var index = 2;
        while (index + 3 < data.Length)
        {
            if (data[index] != 0xFF)
            {
                index++;
                continue;
            }
            var marker = data[index + 1];
            index += 2;
            if (marker is 0xD8 or 0xD9) continue;
            if (marker == 0xDA) break;
            if (index + 1 >= data.Length) return null;
            var length = (data[index] << 8) | data[index + 1];
            if (length < 2) return null;
            var isSof = marker is >= 0xC0 and <= 0xCF &&
                        marker is not (0xC4 or 0xC8 or 0xCC);
            if (isSof && index + 7 < data.Length)
            {
                var height = (data[index + 3] << 8) | data[index + 4];
                var width = (data[index + 5] << 8) | data[index + 6];
                return width > 0 && height > 0 ? (width, height) : null;
            }
            index += length;
        }
        return null;
    }
}