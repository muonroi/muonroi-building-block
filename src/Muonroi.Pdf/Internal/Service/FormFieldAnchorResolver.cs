namespace Muonroi.Pdf.Internal.Service;

/// <summary>
/// Resolves placeholder-anchored AcroForm fields
/// (<see cref="PdfFormField.Anchor"/>) to absolute page coordinates after
/// layout + pagination, by locating the placeholder in the positioned
/// elements: a <c>data-mr-field="key"</c> element (inline span, block, or
/// table cell) or a <c>{{key}}</c> text token. Absolute-coordinate fields
/// pass through untouched, so both placement styles compose in one render.
/// </summary>
[SuppressMessage("Muonroi.CodeStandards", "MSTD0001",
    Justification = "PdfFormatException is the public PDF-contract exception type; consumers catch it directly.")]
internal static class FormFieldAnchorResolver
{
    public static PdfRenderOptions Resolve(PdfRenderOptions options, PositionedPageList pages)
    {
        if (options.FormFields is not { Count: > 0 } fields ||
            fields.All(f => f.Anchor is null))
            return options;

        // Element placeholders, first occurrence per key in document order.
        // The same key at two distinct positions on ONE page is ambiguous and
        // fails; repeats across pages (repeating table header / running
        // header stamps) resolve to the first occurrence.
        var elementAnchors = new Dictionary<string, (int Page, Rect Rect)>(StringComparer.Ordinal);
        var duplicateKeys = new HashSet<string>(StringComparer.Ordinal);
        for (int p = 0; p < pages.Pages.Count; p++)
        {
            foreach (PositionedElement el in pages.Pages[p].Elements)
            {
                string? key = el.Source.Source?.GetAttribute("data-mr-field");
                if (string.IsNullOrWhiteSpace(key)) continue;
                key = key.Trim();
                if (!elementAnchors.TryGetValue(key, out (int Page, Rect Rect) existing))
                {
                    elementAnchors[key] = (p, el.Position);
                }
                else if (existing.Page == p &&
                         (Math.Abs(existing.Rect.X - el.Position.X) > 0.5f ||
                          Math.Abs(existing.Rect.Y - el.Position.Y) > 0.5f))
                {
                    duplicateKeys.Add(key);
                }
            }
        }

        var resolved = new PdfFormField[fields.Count];
        for (int i = 0; i < fields.Count; i++)
        {
            PdfFormField field = fields[i];
            if (field.Anchor is not { } anchor)
            {
                resolved[i] = field;
                continue;
            }

            string key = anchor.Key;
            if (key.Length == 0)
                throw new PdfFormatException("FORM-ANCHOR-INVALID",
                    $"Form field '{field.Name}' has an empty placeholder anchor.");
            if (duplicateKeys.Contains(key))
                throw new PdfFormatException("FORM-ANCHOR-DUPLICATE",
                    $"Placeholder '{key}' for form field '{field.Name}' matches " +
                    "multiple data-mr-field elements on the same page; " +
                    "placeholder keys must be unique per page.");

            (int page, Rect rect, bool fromElement) = Locate(key, field, elementAnchors, pages);
            float width = anchor.MatchPlaceholderSize && fromElement && rect.Width > 0f
                ? rect.Width
                : field.Width;
            float height = anchor.MatchPlaceholderSize && fromElement && rect.Height > 0f
                ? rect.Height
                : field.Height;
            resolved[i] = field with
            {
                PageIndex = page,
                X = rect.X + anchor.OffsetX,
                Y = rect.Y + anchor.OffsetY,
                Width = width,
                Height = height,
                Anchor = null,
            };
        }

        return options with { FormFields = resolved };
    }

    private static (int Page, Rect Rect, bool FromElement) Locate(
        string key,
        PdfFormField field,
        Dictionary<string, (int Page, Rect Rect)> elementAnchors,
        PositionedPageList pages)
    {
        if (elementAnchors.TryGetValue(key, out (int Page, Rect Rect) hit))
            return (hit.Page, hit.Rect, true);

        // Text token {{key}} as its own word. First occurrence in reading
        // order wins; the token text is hidden so only the widget shows.
        string token = "{{" + key + "}}";
        (int Page, PositionedElement Element)? best = null;
        for (int p = 0; p < pages.Pages.Count; p++)
        {
            foreach (PositionedElement el in pages.Pages[p].Elements)
            {
                if (el.RenderedText is null ||
                    !el.RenderedText.Contains(token, StringComparison.Ordinal))
                    continue;
                if (best is null ||
                    p < best.Value.Page ||
                    (p == best.Value.Page &&
                     (el.Position.Y < best.Value.Element.Position.Y - 0.5f ||
                      (Math.Abs(el.Position.Y - best.Value.Element.Position.Y) <= 0.5f &&
                       el.Position.X < best.Value.Element.Position.X))))
                {
                    best = (p, el);
                }
            }
        }

        if (best is { } found)
        {
            string rendered = found.Element.RenderedText ?? string.Empty;
            found.Element.RenderedText =
                rendered.Replace(token, string.Empty, StringComparison.Ordinal);
            return (found.Page, found.Element.Position, false);
        }

        throw new PdfFormatException("FORM-ANCHOR-NOT-FOUND",
            $"Placeholder '{key}' for form field '{field.Name}' was not found in the " +
            $"template. Add an element with data-mr-field=\"{key}\" or the text " +
            $"token {{{{{key}}}}} to the HTML.");
    }
}
