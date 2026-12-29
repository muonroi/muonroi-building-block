// Typed Pdf* exceptions are the public error contract for untrusted-input parsing.
#pragma warning disable MSTD0001, MSTD0002
namespace Muonroi.Pdf.Rasterizer.Internal;

/// <summary>PDF function evaluation (types 0 sampled, 2 exponential, 3 stitching).</summary>
internal static class PdfFunction
{
    public static double[]? Evaluate(PdfDoc doc, PdfVal? value, double[] input)
    {
        PdfVal? resolved = value is null ? null : doc.Resolve(value);
        PdfDictVal? dict = resolved switch
        {
            PdfDictVal d => d,
            PdfStreamVal s => s.Dict,
            _ => null,
        };
        if (dict is null) return null;
        int type = (int)doc.Num(dict.Get("FunctionType"), -1);
        double[] domain = Numbers(doc, dict.Get("Domain"), [0, 1]);
        double[] range = Numbers(doc, dict.Get("Range"), []);
        double[] clamped = input.Select((v, i) =>
            Math.Clamp(v, domain[Math.Min(i * 2, domain.Length - 2)],
                domain[Math.Min(i * 2 + 1, domain.Length - 1)])).ToArray();
        double[]? output = type switch
        {
            0 => EvaluateSampled(doc, (PdfStreamVal)resolved!, clamped),
            2 => EvaluateExponential(doc, dict, clamped[0]),
            3 => EvaluateStitching(doc, dict, clamped),
            _ => null,
        };
        if (output is null) return null;
        for (int i = 0; i < output.Length && i * 2 + 1 < range.Length; i++)
            output[i] = Math.Clamp(output[i], range[i * 2], range[i * 2 + 1]);
        return output;
    }

    public static double[] Numbers(PdfDoc doc, PdfVal? value, double[] fallback)
    {
        if (value is null || doc.Resolve(value) is not PdfArr array) return fallback;
        return array.Items.Select(v => doc.Num(v)).ToArray();
    }

    private static double[] EvaluateExponential(PdfDoc doc, PdfDictVal dict, double x)
    {
        double[] c0 = Numbers(doc, dict.Get("C0"), [0]);
        double[] c1 = Numbers(doc, dict.Get("C1"), [1]);
        double n = doc.Num(dict.Get("N"), 1);
        double t = Math.Pow(Math.Clamp(x, 0, 1), n);
        return c0.Select((v, i) => v + t * ((i < c1.Length ? c1[i] : 1) - v)).ToArray();
    }

    private static double[]? EvaluateStitching(PdfDoc doc, PdfDictVal dict, double[] input)
    {
        if (doc.Resolve(dict.Get("Functions") ?? new PdfNull()) is not PdfArr functions)
            return null;
        double[] bounds = Numbers(doc, dict.Get("Bounds"), []);
        double[] encode = Numbers(doc, dict.Get("Encode"), []);
        double x = input[0];
        int index = 0;
        while (index < bounds.Length && x > bounds[index]) index++;
        if (index >= functions.Items.Count) index = functions.Items.Count - 1;
        double[] domain = Numbers(doc, dict.Get("Domain"), [0, 1]);
        double lo = index == 0 ? domain[0] : bounds[index - 1];
        double hi = index < bounds.Length ? bounds[index] : domain[1];
        double e0 = index * 2 < encode.Length ? encode[index * 2] : 0;
        double e1 = index * 2 + 1 < encode.Length ? encode[index * 2 + 1] : 1;
        double mapped = hi > lo ? e0 + (x - lo) * (e1 - e0) / (hi - lo) : e0;
        return Evaluate(doc, functions.Items[index], [mapped]);
    }

    private static double[] EvaluateSampled(PdfDoc doc, PdfStreamVal stream, double[] input)
    {
        PdfDictVal dict = stream.Dict;
        double[] size = Numbers(doc, dict.Get("Size"), [2]);
        int bits = (int)doc.Num(dict.Get("BitsPerSample"), 8);
        double[] domain = Numbers(doc, dict.Get("Domain"), [0, 1]);
        double[] range = Numbers(doc, dict.Get("Range"), [0, 1]);
        int outputs = range.Length / 2;
        double[] encode = Numbers(doc, dict.Get("Encode"),
            size.SelectMany(s => new[] { 0.0, s - 1 }).ToArray());
        byte[] data = doc.DecodeStream(stream);
        // 1-input sampled functions cover Separation/shading in practice;
        // multi-input uses nearest sample on the first axis only (v1 limit).
        double x = Math.Clamp(input[0], domain[0], domain[1]);
        double e = domain[1] > domain[0]
            ? encode[0] + (x - domain[0]) * (encode[1] - encode[0]) / (domain[1] - domain[0])
            : encode[0];
        int index = (int)Math.Clamp(Math.Round(e), 0, size[0] - 1);
        var result = new double[outputs];
        int maxSample = (1 << bits) - 1;
        for (int o = 0; o < outputs; o++)
        {
            int sampleIndex = index * outputs + o;
            int sample = bits switch
            {
                8 => sampleIndex < data.Length ? data[sampleIndex] : 0,
                16 => sampleIndex * 2 + 1 < data.Length
                    ? (data[sampleIndex * 2] << 8) | data[sampleIndex * 2 + 1] : 0,
                _ => ExtractBits(data, sampleIndex, bits),
            };
            double r0 = range[o * 2], r1 = range[o * 2 + 1];
            result[o] = r0 + sample / (double)maxSample * (r1 - r0);
        }
        return result;
    }

    internal static int ExtractBits(byte[] data, int sampleIndex, int bits)
    {
        int bitPos = sampleIndex * bits;
        int value = 0;
        for (int i = 0; i < bits; i++)
        {
            int byteIndex = (bitPos + i) / 8;
            if (byteIndex >= data.Length) break;
            int bit = (data[byteIndex] >> (7 - (bitPos + i) % 8)) & 1;
            value = (value << 1) | bit;
        }
        return value;
    }
}

/// <summary>Color space conversion to RGB (Device/Cal/ICC/Indexed/Separation/DeviceN/Lab).</summary>
internal sealed class ColorSpace
{
    private readonly PdfDoc _doc;
    private readonly string _family;
    private readonly PdfVal? _definition;
    private ColorSpace? _base;
    private byte[]? _lookup;
    private int _hival;

    public int Components { get; }

    private ColorSpace(PdfDoc doc, string family, PdfVal? definition, int components)
    {
        _doc = doc;
        _family = family;
        _definition = definition;
        Components = components;
    }

    public static ColorSpace Parse(PdfDoc doc, PdfVal? value, PdfDictVal? resources)
    {
        PdfVal? resolved = value is null ? null : doc.Resolve(value);
        // Named color space from resources /ColorSpace dict.
        if (resolved is PdfNameVal name && resources is not null
            && doc.ResolveDict(resources.Get("ColorSpace")) is { } spaces
            && spaces.Get(name.Value) is { } named)
        {
            return Parse(doc, named, resources);
        }
        switch (resolved)
        {
            case PdfNameVal n:
                return n.Value switch
                {
                    "DeviceGray" or "G" => new ColorSpace(doc, "DeviceGray", null, 1),
                    "DeviceCMYK" or "CMYK" => new ColorSpace(doc, "DeviceCMYK", null, 4),
                    "Pattern" => new ColorSpace(doc, "Pattern", null, 0),
                    _ => new ColorSpace(doc, "DeviceRGB", null, 3),
                };
            case PdfArr array when array.Items.Count > 0:
            {
                string family = (doc.Resolve(array.Items[0]) as PdfNameVal)?.Value ?? "DeviceRGB";
                switch (family)
                {
                    case "ICCBased":
                    {
                        PdfDictVal? profile = array.Items.Count > 1
                            ? doc.ResolveDict(array.Items[1]) : null;
                        int n = (int)doc.Num(profile?.Get("N"), 3);
                        string mapped = n switch { 1 => "DeviceGray", 4 => "DeviceCMYK", _ => "DeviceRGB" };
                        return new ColorSpace(doc, mapped, null, n);
                    }
                    case "Indexed" or "I":
                    {
                        var space = new ColorSpace(doc, "Indexed", array, 1)
                        {
                            _base = Parse(doc, array.Items[1], resources),
                            _hival = (int)doc.Num(array.Items[2]),
                        };
                        space._lookup = doc.Resolve(array.Items[3]) switch
                        {
                            PdfStr s => s.Bytes,
                            PdfStreamVal stream => doc.DecodeStream(stream),
                            _ => [],
                        };
                        return space;
                    }
                    case "Separation":
                    {
                        var space = new ColorSpace(doc, "Separation", array, 1)
                        {
                            _base = Parse(doc, array.Items[2], resources),
                        };
                        return space;
                    }
                    case "DeviceN":
                    {
                        int count = doc.Resolve(array.Items[1]) is PdfArr names ? names.Items.Count : 1;
                        var space = new ColorSpace(doc, "DeviceN", array, count)
                        {
                            _base = Parse(doc, array.Items[2], resources),
                        };
                        return space;
                    }
                    case "CalGray":
                        return new ColorSpace(doc, "DeviceGray", null, 1);
                    case "CalRGB":
                        return new ColorSpace(doc, "DeviceRGB", null, 3);
                    case "Lab":
                        return new ColorSpace(doc, "Lab", array, 3);
                    case "Pattern":
                        return new ColorSpace(doc, "Pattern",
                            array.Items.Count > 1 ? array.Items[1] : null,
                            array.Items.Count > 1 ? Parse(doc, array.Items[1], resources).Components : 0)
                        {
                            _base = array.Items.Count > 1
                                ? Parse(doc, array.Items[1], resources) : null,
                        };
                    default:
                        return Parse(doc, new PdfNameVal(family), resources);
                }
            }
            default:
                return new ColorSpace(doc, "DeviceRGB", null, 3);
        }
    }

    public RgbaColor ToRgb(double[] components, double alpha)
    {
        double C(int i, double fallback = 0) =>
            i < components.Length ? Math.Clamp(components[i], 0, 1) : fallback;
        return _family switch
        {
            "DeviceGray" => RgbaColor.FromGray(C(0), alpha),
            "DeviceCMYK" => RgbaColor.FromCmyk(C(0), C(1), C(2), C(3), alpha),
            "Indexed" => IndexedToRgb(components, alpha),
            "Separation" or "DeviceN" => TintToRgb(components, alpha),
            "Lab" => LabToRgb(components, alpha),
            "Pattern" => _base?.ToRgb(components, alpha) ?? RgbaColor.Black.WithAlpha(alpha),
            _ => new RgbaColor(C(0), C(1), C(2), alpha),
        };
    }

    private RgbaColor IndexedToRgb(double[] components, double alpha)
    {
        if (_base is null || _lookup is null) return RgbaColor.Black.WithAlpha(alpha);
        int index = Math.Clamp((int)Math.Round(components.Length > 0 ? components[0] : 0), 0, _hival);
        int stride = _base.Components;
        var baseComponents = new double[stride];
        for (int i = 0; i < stride; i++)
        {
            int offset = index * stride + i;
            baseComponents[i] = offset < _lookup.Length ? _lookup[offset] / 255.0 : 0;
        }
        return _base.ToRgb(baseComponents, alpha);
    }

    private RgbaColor TintToRgb(double[] components, double alpha)
    {
        if (_definition is PdfArr array && array.Items.Count > 3 && _base is not null)
        {
            double[]? tinted = PdfFunction.Evaluate(_doc, array.Items[3], components);
            if (tinted is not null) return _base.ToRgb(tinted, alpha);
        }
        // Fallback: treat tint as ink density on white.
        double tint = components.Length > 0 ? Math.Clamp(components[0], 0, 1) : 0;
        return RgbaColor.FromGray(1 - tint, alpha);
    }

    private static RgbaColor LabToRgb(double[] components, double alpha)
    {
        // CIE L*a*b* (D65) -> XYZ -> sRGB, components already decode-mapped
        // by caller for images; for color operators L is 0..100, a/b -128..127
        // when passed raw, so detect range.
        double l = components.Length > 0 ? components[0] : 0;
        double a = components.Length > 1 ? components[1] : 0;
        double b = components.Length > 2 ? components[2] : 0;
        if (l <= 1 && Math.Abs(a) <= 1 && Math.Abs(b) <= 1)
        {
            l *= 100; a = a * 255 - 128; b = b * 255 - 128;
        }
        double fy = (l + 16) / 116;
        double fx = fy + a / 500;
        double fz = fy - b / 200;
        static double F(double t) => t * t * t > 0.008856 ? t * t * t : (t - 16.0 / 116) / 7.787;
        double x = 0.95047 * F(fx), y = l > 7.9996 ? Math.Pow(fy, 3) : l / 903.3, z = 1.08883 * F(fz);
        double r = x * 3.2406 + y * -1.5372 + z * -0.4986;
        double g = x * -0.9689 + y * 1.8758 + z * 0.0415;
        double bl = x * 0.0557 + y * -0.2040 + z * 1.0570;
        static double Gamma(double v) =>
            v <= 0.0031308 ? 12.92 * v : 1.055 * Math.Pow(Math.Max(v, 0), 1 / 2.4) - 0.055;
        return new RgbaColor(
            Math.Clamp(Gamma(r), 0, 1), Math.Clamp(Gamma(g), 0, 1),
            Math.Clamp(Gamma(bl), 0, 1), alpha);
    }
}

/// <summary>Decoded image XObject / inline image ready for Canvas.DrawImage.</summary>
internal sealed record DecodedImage(byte[] Rgba, int Width, int Height, bool Interpolate);

internal static class ImageDecoder
{
    public static DecodedImage? Decode(PdfDoc doc, PdfStreamVal stream,
        PdfDictVal? resources, RgbaColor fillColor)
    {
        PdfDictVal dict = stream.Dict;
        int width = (int)doc.Num(dict.Get("Width") ?? dict.Get("W"));
        int height = (int)doc.Num(dict.Get("Height") ?? dict.Get("H"));
        if (width <= 0 || height <= 0 || (long)width * height > 100_000_000) return null;
        bool imageMask = doc.Resolve(dict.Get("ImageMask") ?? dict.Get("IM") ?? new PdfNull())
            is PdfBool { Value: true };
        bool interpolate = doc.Resolve(dict.Get("Interpolate") ?? dict.Get("I") ?? new PdfNull())
            is PdfBool { Value: true };
        List<string> filters = doc.FilterNames(dict);

        if (filters.Contains("DCTDecode") || filters.Contains("DCT"))
        {
            (byte[] jpegRgba, int w, int h) = JpegDecoder.Decode(stream.Raw);
            ApplySMaskAndMask(doc, dict, jpegRgba, w, h);
            return new DecodedImage(jpegRgba, w, h, interpolate);
        }
        if (filters.Any(f => f is "JPXDecode" or "JBIG2Decode" or "CCITTFaxDecode" or "CCF"))
        {
            throw new PdfFormatException("rasterizer.image-filter",
                $"Image filter {string.Join(",", filters)} is not supported in v1 " +
                "(supported: Flate/raw, DCTDecode/JPEG, ASCII85/Hex, RunLength, LZW).");
        }

        byte[] data = doc.DecodeStream(stream);
        int bpc = (int)doc.Num(dict.Get("BitsPerComponent") ?? dict.Get("BPC"), imageMask ? 1 : 8);
        ColorSpace space = imageMask
            ? ColorSpace.Parse(doc, new PdfNameVal("DeviceGray"), resources)
            : ColorSpace.Parse(doc, dict.Get("ColorSpace") ?? dict.Get("CS"), resources);
        int components = imageMask ? 1 : Math.Max(1, space.Components);
        double[] decode = PdfFunction.Numbers(doc, dict.Get("Decode") ?? dict.Get("D"),
            Enumerable.Range(0, components).SelectMany(_ => new[] { 0.0, 1.0 }).ToArray());
        var rgba = new byte[checked(width * height * 4)];
        int maxSample = (1 << bpc) - 1;
        // Color-key mask ranges (in sample values).
        double[]? colorKey = doc.Resolve(dict.Get("Mask") ?? new PdfNull()) is PdfArr maskArray
            ? maskArray.Items.Select(v => doc.Num(v)).ToArray() : null;

        for (int y = 0; y < height; y++)
        {
            int rowBitStart = y * ((width * components * bpc + 7) / 8) * 8;
            for (int x = 0; x < width; x++)
            {
                var samples = new double[components];
                bool masked = colorKey is not null;
                for (int c = 0; c < components; c++)
                {
                    int sampleIndex = (x * components + c);
                    int sample = bpc == 8
                        ? Sample8(data, rowBitStart / 8 + sampleIndex)
                        : PdfFunction.ExtractBits(data, rowBitStart + sampleIndex * bpc, bpc);
                    if (colorKey is not null && c * 2 + 1 < colorKey.Length
                        && (sample < colorKey[c * 2] || sample > colorKey[c * 2 + 1]))
                        masked = false;
                    double dmin = c * 2 < decode.Length ? decode[c * 2] : 0;
                    double dmax = c * 2 + 1 < decode.Length ? decode[c * 2 + 1] : 1;
                    // Indexed color spaces take the raw index, not decode-mapped.
                    samples[c] = dmin + sample / (double)maxSample * (dmax - dmin);
                    if (space.Components == 1 && !imageMask && IsIndexed(doc, dict))
                        samples[c] = sample;
                }
                int i = (y * width + x) * 4;
                if (imageMask)
                {
                    // Stencil: decoded value 1 paints with the fill color
                    // (default Decode [0 1]); Decode [1 0] inverts.
                    double paint = Math.Clamp(samples[0], 0, 1);
                    rgba[i] = Canvas.ToByte(fillColor.R);
                    rgba[i + 1] = Canvas.ToByte(fillColor.G);
                    rgba[i + 2] = Canvas.ToByte(fillColor.B);
                    rgba[i + 3] = Canvas.ToByte(paint * fillColor.A);
                }
                else
                {
                    RgbaColor color = space.ToRgb(samples, masked ? 0 : 1);
                    rgba[i] = Canvas.ToByte(color.R);
                    rgba[i + 1] = Canvas.ToByte(color.G);
                    rgba[i + 2] = Canvas.ToByte(color.B);
                    rgba[i + 3] = Canvas.ToByte(color.A);
                }
            }
        }
        ApplySMaskAndMask(doc, dict, rgba, width, height);
        return new DecodedImage(rgba, width, height, interpolate);
    }

    private static bool IsIndexed(PdfDoc doc, PdfDictVal dict)
    {
        PdfVal? cs = dict.Get("ColorSpace") ?? dict.Get("CS");
        return cs is not null && doc.Resolve(cs) is PdfArr array && array.Items.Count > 0
            && (doc.Resolve(array.Items[0]) as PdfNameVal)?.Value is "Indexed" or "I";
    }

    private static int Sample8(byte[] data, int index) =>
        index >= 0 && index < data.Length ? data[index] : 0;

    private static void ApplySMaskAndMask(PdfDoc doc, PdfDictVal dict,
        byte[] rgba, int width, int height)
    {
        if (doc.Resolve(dict.Get("SMask") ?? new PdfNull()) is PdfStreamVal smask)
        {
            DecodedImage? alphaImage = Decode(doc, smask, null, RgbaColor.Black);
            if (alphaImage is not null)
            {
                for (int y = 0; y < height; y++)
                {
                    for (int x = 0; x < width; x++)
                    {
                        int sx = Math.Min(alphaImage.Width - 1, x * alphaImage.Width / width);
                        int sy = Math.Min(alphaImage.Height - 1, y * alphaImage.Height / height);
                        int alpha = alphaImage.Rgba[(sy * alphaImage.Width + sx) * 4];
                        int i = (y * width + x) * 4;
                        rgba[i + 3] = (byte)(rgba[i + 3] * alpha / 255);
                    }
                }
            }
        }
        if (doc.Resolve(dict.Get("Mask") ?? new PdfNull()) is PdfStreamVal mask)
        {
            DecodedImage? maskImage = Decode(doc, mask, null, RgbaColor.Black);
            if (maskImage is not null)
            {
                for (int y = 0; y < height; y++)
                {
                    for (int x = 0; x < width; x++)
                    {
                        int sx = Math.Min(maskImage.Width - 1, x * maskImage.Width / width);
                        int sy = Math.Min(maskImage.Height - 1, y * maskImage.Height / height);
                        int maskAlpha = maskImage.Rgba[(sy * maskImage.Width + sx) * 4 + 3];
                        int i = (y * width + x) * 4;
                        rgba[i + 3] = (byte)(rgba[i + 3] * (255 - maskAlpha) / 255);
                    }
                }
            }
        }
    }
}
