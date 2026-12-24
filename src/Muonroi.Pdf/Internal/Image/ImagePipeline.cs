namespace Muonroi.Pdf.Internal.Image;

[SuppressMessage("Muonroi.CodeStandards", "MSTD0001",
    Justification = "PdfInputLimitException is the public PDF-contract exception type; consumers catch it directly. Cannot change hierarchy.")]
[SuppressMessage("Muonroi.CodeStandards", "MSTD0003",
    Justification = "Internal PDF pipeline helper is instantiated without DI; Debug.WriteLine is a DEBUG-only trace for skipped resources, compiled out in Release.")]
internal sealed class ImagePipeline
{
    internal Task<IReadOnlyDictionary<string, DecodedImage>> ResolveAsync(
        IStyledDocument doc,
        IResourceResolver resolver,
        IImageDecoder decoder,
        PdfConfigs.PdfLimits limits,
        CancellationToken ct)
        => ResolveAsync(doc, null, resolver, decoder, limits, ct);

    // Phase 13: also resolve <img>/background images declared in running header/footer fragment
    // documents so a header logo embeds + renders, not just body images.
    internal async Task<IReadOnlyDictionary<string, DecodedImage>> ResolveAsync(
        IStyledDocument doc,
        IReadOnlyList<IStyledDocument>? extraDocs,
        IResourceResolver resolver,
        IImageDecoder decoder,
        PdfConfigs.PdfLimits limits,
        CancellationToken ct,
        string? watermarkSource = null)
    {
        _ = limits; // all PdfLimits members are compile-time constants; referenced by type below

        var dict = new Dictionary<string, DecodedImage>(StringComparer.Ordinal);

        IEnumerable<string> allSrcs = CollectImageSrcs(doc.Root);
        if (extraDocs is not null)
        {
            foreach (IStyledDocument extra in extraDocs)
                allSrcs = allSrcs.Concat(CollectImageSrcs(extra.Root));
        }
        if (!string.IsNullOrWhiteSpace(watermarkSource))
            allSrcs = allSrcs.Append(watermarkSource);
        IEnumerable<string> srcs = allSrcs.Distinct(StringComparer.Ordinal);

        foreach (string src in srcs)
        {
            ct.ThrowIfCancellationRequested();

            DecodedImage decoded;

            if (src.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
            {
                (ReadOnlyMemory<byte> bytes, string contentType) = DataUriDecoder.Decode(src);
                decoded = decoder.Decode(bytes.Span, contentType);
            }
            else
            {
                Uri uri;
                try
                {
                    uri = new Uri(src, UriKind.Absolute);
                }
                catch (UriFormatException ex)
                {
                    Debug.WriteLine($"[ImagePipeline] Skipping malformed image URI: {src} — {ex.Message}");
                    continue;
                }

                ResourceResult? result = await resolver.ResolveAsync(uri, contentTypeHint: null, ct).ConfigureAwait(false);

                if (result is null)
                {
                    Debug.WriteLine($"[ImagePipeline] Image not resolved: {src}");
                    continue;
                }

                decoded = decoder.Decode(result.Bytes.Span, result.ContentType);
            }

            if ((long)decoded.Width * decoded.Height > PdfConfigs.PdfLimits.Defaults.MaxImagePixels)
                throw new PdfInputLimitException(
                    "IMG-MAX-PIXELS",
                    "MaxImagePixels",
                    (long)decoded.Width * decoded.Height,
                    PdfConfigs.PdfLimits.Defaults.MaxImagePixels);

            dict[src] = decoded;
        }

        return dict;
    }

    // Walk in source order with one iterator per document. Keep only the current
    // ancestor path even for wide tables and skip text leaves without a CSS lookup.
    private static IEnumerable<string> CollectImageSrcs(IStyledNode root)
    {
        var path = new Stack<(IReadOnlyList<IStyledNode> Nodes, int Next)>();
        var node = root;
        while (true)
        {
            if (node.IsElement && node.LocalName == "img" && node.GetAttribute("src") is { Length: > 0 } src)
                yield return src;
            if (!node.IsText && DataUriDecoder.TryExtractCssDataUri(node.Style?.GetValue("background-image"), out string uri))
                yield return uri;

            var children = node.Children;
            if (children.Count > 0)
            {
                if (children.Count > 1) path.Push((children, 1));
                node = children[0];
                continue;
            }

            if (!path.TryPop(out var frame)) yield break;
            node = frame.Nodes[frame.Next];
            if (frame.Next + 1 < frame.Nodes.Count) path.Push((frame.Nodes, frame.Next + 1));
        }
    }
}
