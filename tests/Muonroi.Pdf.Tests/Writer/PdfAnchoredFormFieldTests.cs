namespace Muonroi.Pdf.Tests.Writer;

/// <summary>
/// Placeholder-anchored AcroForm fields: the widget page/rectangle is computed
/// from where the placeholder (<c>data-mr-field</c> element or <c>{{key}}</c>
/// text token) lands after layout + pagination, instead of absolute
/// coordinates. Absolute fields keep working alongside anchored ones.
/// </summary>
[Collection(PdfRenderCollection.Name)]
public sealed class PdfAnchoredFormFieldTests
{
    // A4 portrait, default 10mm margins (28.35pt). Label column 160pt wide,
    // placeholder spans sized like the fields they anchor.
    // Label column is a real table column (30% of ~539pt content width), so
    // anchored fields must land at x ≈ 28 + 162 ≈ 190pt.
    private const string FormHtml = """
        <html><head><style>
          body{font-family:Arial,sans-serif;font-size:11pt;margin:0;}
          table{width:100%;border-collapse:separate;border-spacing:0;table-layout:fixed;}
          td{padding:5pt 0;vertical-align:top;}
        </style></head><body>
        <h1>Phiếu xác nhận đơn hàng</h1>
        <table><tbody>
        <tr><td style="width:30%;">Họ và tên *</td><td><span data-mr-field="customer_name" style="display:inline-block;width:240pt;height:20pt"></span></td></tr>
        <tr><td>Số điện thoại *</td><td><span data-mr-field="phone" style="display:inline-block;width:240pt;height:20pt"></span></td></tr>
        <tr><td>Hình thức thanh toán</td><td><span data-mr-field="payment_method" style="display:inline-block;width:240pt;height:20pt"></span></td></tr>
        <tr><td colspan="2"><span data-mr-field="agree_terms" style="display:inline-block;width:14pt;height:14pt"></span> Tôi đồng ý với điều khoản mua hàng *</td></tr>
        <tr><td>Ghi chú</td><td>{{note}}</td></tr>
        </tbody></table>
        </body></html>
        """;

    private static PdfFormField[] AnchoredFields() => new[]
    {
        PdfFormField.Text("customer_name", 0, 0, 0, 240, 20,
            defaultValue: "Nguyễn Văn An", required: true,
            tooltip: "Họ và tên người nhận hàng").AnchoredTo("customer_name"),
        PdfFormField.Text("phone", 0, 0, 0, 240, 20, required: true).AnchoredTo("{{phone}}"),
        PdfFormField.DropDown("payment_method",
            new[] { "Tiền mặt", "Chuyển khoản", "Thẻ ngân hàng" }, 0, 0, 0, 240, 20,
            defaultValue: "Chuyển khoản").AnchoredTo("payment_method"),
        PdfFormField.CheckBox("agree_terms", 0, 0, 0, 14, required: true).AnchoredTo("agree_terms"),
        PdfFormField.Text("note", 0, 0, 0, 300, 20, multiline: true).AnchoredTo("note"),
        // Absolute-coordinate field composes with anchored ones (legacy API).
        PdfFormField.Text("legacy_code", 0, 36, 760, 120, 18),
    };

    [Fact]
    public async Task AnchoredFields_ResolveToPlaceholderPositions()
    {
        (byte[] pdf, PdfRenderResult meta) = await MPdf.RenderToBytesAsync(
            FormHtml, new PdfRenderOptions { FormFields = AnchoredFields() });

        meta.PageCount.Should().Be(1);
        string text = Encoding.Latin1.GetString(pdf);
        Regex.Matches(text, "/Subtype /Widget").Count.Should().Be(6);

        // customer_name sits right of the 160pt label column (margin 28.35 +
        // label 160 ≈ 188pt, plus inter-word space), not at the 0,0 the
        // factory was given; width matches the placeholder/field 240pt.
        (float x, float yBottom, float x2, float yTop) = FieldRect(text, "customer_name");
        x.Should().BeGreaterThan(180f).And.BeLessThan(210f);
        (x2 - x).Should().BeApproximately(240f, 1f);
        (yTop - yBottom).Should().BeApproximately(20f, 1f);

        // phone is one row below customer_name (smaller PDF y), same x.
        var phone = FieldRect(text, "phone");
        phone.X.Should().BeApproximately(x, 1f);
        phone.YTop.Should().BeLessThan(yTop - 20f);

        // Checkbox anchors at the left margin.
        var agree = FieldRect(text, "agree_terms");
        agree.X.Should().BeApproximately(28.35f, 2f);
        (agree.X2 - agree.X).Should().BeApproximately(14f, 1f);

        // Text-token anchor: note field starts in the value column.
        var note = FieldRect(text, "note");
        note.X.Should().BeGreaterThan(180f);
        (note.X2 - note.X).Should().BeApproximately(300f, 1f);

        // Vietnamese default value survives anchoring (UTF-16BE /V).
        text.Should().Contain("/V <FEFF");
        text.Should().Contain("/T (legacy_code)");
    }

    [Fact]
    public async Task AnchoredField_FollowsPlaceholderToSecondPage()
    {
        string html = """
            <html><body><h1>Trang một</h1>
            <p style="page-break-before:always;">Địa chỉ giao hàng:
            <span data-mr-field="address" style="display:inline-block;width:260pt;height:20pt"></span></p>
            </body></html>
            """;
        (byte[] pdf, PdfRenderResult meta) = await MPdf.RenderToBytesAsync(html,
            new PdfRenderOptions
            {
                FormFields = new[]
                {
                    PdfFormField.Text("address", 0, 0, 0, 260, 20, required: true)
                        .AnchoredTo("address"),
                },
            });

        meta.PageCount.Should().Be(2);
        string text = Encoding.Latin1.GetString(pdf);
        FieldPageIndex(text, "address").Should().Be(1);
    }

    [Fact]
    public async Task AnchoredField_PageBreakBeforeOnFirstContent_NoBlankPage()
    {
        // The tall inline-block placeholder sorts before the text leaf carrying
        // the propagated break; when that line is the page's first content the
        // break must be suppressed, not strand the placeholder on a blank page.
        string html = """
            <html><body>
            <p style="page-break-before:always;">Địa chỉ giao hàng:
            <span data-mr-field="address" style="display:inline-block;width:260pt;height:20pt"></span></p>
            </body></html>
            """;
        (byte[] pdf, PdfRenderResult meta) = await MPdf.RenderToBytesAsync(html,
            new PdfRenderOptions
            {
                FormFields = new[]
                {
                    PdfFormField.Text("address", 0, 0, 0, 260, 20, required: true)
                        .AnchoredTo("address"),
                },
            });

        meta.PageCount.Should().Be(1);
        FieldPageIndex(Encoding.Latin1.GetString(pdf), "address").Should().Be(0);
    }

    [Fact]
    public async Task AnchoredField_PageBreakAfter_KeepsPlaceholderOnFirstPage()
    {
        string html = """
            <html><body>
            <p style="page-break-after:always;">Địa chỉ giao hàng:
            <span data-mr-field="address" style="display:inline-block;width:260pt;height:20pt"></span></p>
            <h1>Trang hai</h1>
            </body></html>
            """;
        (byte[] pdf, PdfRenderResult meta) = await MPdf.RenderToBytesAsync(html,
            new PdfRenderOptions
            {
                FormFields = new[]
                {
                    PdfFormField.Text("address", 0, 0, 0, 260, 20, required: true)
                        .AnchoredTo("address"),
                },
            });

        meta.PageCount.Should().Be(2);
        FieldPageIndex(Encoding.Latin1.GetString(pdf), "address").Should().Be(0);
    }

    [Fact]
    public async Task AnchoredField_MatchPlaceholderSize_UsesElementRect()
    {
        // Field factory size deliberately differs from the placeholder size.
        (byte[] pdf, _) = await MPdf.RenderToBytesAsync(FormHtml,
            new PdfRenderOptions
            {
                FormFields = new[]
                {
                    PdfFormField.Text("customer_name", 0, 0, 0, 100, 12)
                        .AnchoredTo("customer_name", matchPlaceholderSize: true),
                },
            });

        var rect = FieldRect(Encoding.Latin1.GetString(pdf), "customer_name");
        (rect.X2 - rect.X).Should().BeApproximately(240f, 1f);
        (rect.YTop - rect.YBottom).Should().BeApproximately(20f, 1f);
    }

    [Fact]
    public async Task AnchoredField_Offset_ShiftsWidget()
    {
        (byte[] plain, _) = await MPdf.RenderToBytesAsync(FormHtml,
            new PdfRenderOptions
            {
                FormFields = new[]
                {
                    PdfFormField.Text("customer_name", 0, 0, 0, 240, 20).AnchoredTo("customer_name"),
                },
            });
        (byte[] shifted, _) = await MPdf.RenderToBytesAsync(FormHtml,
            new PdfRenderOptions
            {
                FormFields = new[]
                {
                    PdfFormField.Text("customer_name", 0, 0, 0, 240, 20)
                        .AnchoredTo("customer_name", offsetX: 10, offsetY: 5),
                },
            });

        var a = FieldRect(Encoding.Latin1.GetString(plain), "customer_name");
        var b = FieldRect(Encoding.Latin1.GetString(shifted), "customer_name");
        b.X.Should().BeApproximately(a.X + 10f, 0.6f);
        b.YTop.Should().BeApproximately(a.YTop - 5f, 0.6f); // PDF y grows upward
    }

    [Fact]
    public async Task AnchoredRadioChoices_EachAnchorToOwnPlaceholder()
    {
        string html = """
            <html><body><p>Thanh toán:
            <span data-mr-field="pay_cash" style="display:inline-block;width:14pt;height:14pt"></span> Tiền mặt
            <span data-mr-field="pay_card" style="display:inline-block;width:14pt;height:14pt"></span> Thẻ ngân hàng</p>
            </body></html>
            """;
        (byte[] pdf, _) = await MPdf.RenderToBytesAsync(html,
            new PdfRenderOptions
            {
                FormFields = new[]
                {
                    PdfFormField.Radio("payment", "cash", 0, 0, 0, selectedExportValue: "card")
                        .AnchoredTo("pay_cash"),
                    PdfFormField.Radio("payment", "card", 0, 0, 0).AnchoredTo("pay_card"),
                },
            });

        string text = Encoding.Latin1.GetString(pdf);
        text.Should().Contain("/FT /Btn /T (payment)");
        text.Should().Contain("/V /card");
        // Two widget kids at different x positions.
        var rects = Regex.Matches(text, @"/Rect \[([\d.]+) ([\d.]+) ([\d.]+) ([\d.]+)\]")
            .Select(m => float.Parse(m.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture))
            .ToList();
        rects.Should().HaveCount(2);
        rects[1].Should().BeGreaterThan(rects[0] + 30f);
    }

    [Fact]
    public async Task AnchoredFields_PdfA2b_KeepsConformanceShape()
    {
        (byte[] pdf, _) = await MPdf.RenderToBytesAsync(FormHtml,
            new PdfRenderOptions
            {
                Conformance = PdfAConformance.PdfA2b,
                FormFields = AnchoredFields(),
            });

        string text = Encoding.Latin1.GetString(pdf);
        text.Should().Contain("/AcroForm");
        text.Should().NotContain("/NeedAppearances");
        text.Should().Contain("pdfaid:part"); // PDF/A identification in XMP
        Regex.Matches(text, "/Subtype /Widget").Count.Should().Be(6);
    }

    [Fact]
    public async Task AnchoredField_MissingPlaceholder_Throws()
    {
        Func<Task> act = () => MPdf.RenderToBytesAsync(FormHtml,
            new PdfRenderOptions
            {
                FormFields = new[]
                {
                    PdfFormField.Text("ghost", 0, 0, 0).AnchoredTo("khong_ton_tai"),
                },
            });
        PdfFormatException ex = (await act.Should().ThrowAsync<PdfFormatException>()).Which;
        ex.RuleId.Should().Be("FORM-ANCHOR-NOT-FOUND");
        ex.Message.Should().Contain("khong_ton_tai");
    }

    [Fact]
    public async Task AnchoredField_DuplicatePlaceholderOnPage_Throws()
    {
        string html = """
            <html><body>
            <p><span data-mr-field="dup" style="display:inline-block;width:100pt;height:20pt"></span></p>
            <p><span data-mr-field="dup" style="display:inline-block;width:100pt;height:20pt"></span></p>
            </body></html>
            """;
        Func<Task> act = () => MPdf.RenderToBytesAsync(html,
            new PdfRenderOptions
            {
                FormFields = new[] { PdfFormField.Text("dup", 0, 0, 0).AnchoredTo("dup") },
            });
        PdfFormatException ex = (await act.Should().ThrowAsync<PdfFormatException>()).Which;
        ex.RuleId.Should().Be("FORM-ANCHOR-DUPLICATE");
    }

    [Fact]
    public async Task AnchoredField_InTableCell_ResolvesToCell()
    {
        string html = """
            <html><head><style>table{width:100%;border-collapse:separate;border-spacing:0;table-layout:fixed;}
            td{padding:4pt 6pt;border-bottom:1px solid #cccccc;}</style></head><body>
            <table><tbody>
            <tr><td style="width:30%;">Họ và tên</td><td data-mr-field="customer_name"></td></tr>
            <tr><td>Số điện thoại</td><td data-mr-field="phone"></td></tr>
            </tbody></table></body></html>
            """;
        (byte[] pdf, _) = await MPdf.RenderToBytesAsync(html,
            new PdfRenderOptions
            {
                FormFields = new[]
                {
                    PdfFormField.Text("customer_name", 0, 0, 0, 200, 18)
                        .AnchoredTo("customer_name", matchPlaceholderSize: true),
                    PdfFormField.Text("phone", 0, 0, 0, 200, 18)
                        .AnchoredTo("phone", matchPlaceholderSize: true),
                },
            });

        string text = Encoding.Latin1.GetString(pdf);
        var name = FieldRect(text, "customer_name");
        var phone = FieldRect(text, "phone");
        name.X.Should().BeGreaterThan(150f);          // second column
        (name.X2 - name.X).Should().NotBeApproximately(200f, 1f); // cell width, not factory width
        phone.YTop.Should().BeLessThan(name.YTop);    // second row below first
    }

    // ── PDF structure helpers ───────────────────────────────────────────────

    private static (float X, float YBottom, float X2, float YTop) FieldRect(string pdf, string name)
    {
        Match m = Regex.Match(pdf,
            @"/T \(" + Regex.Escape(name) + @"\)(?: /TU (?:\([^)]*\)|<[0-9A-Fa-f]+>))? /Rect \[([\d.]+) ([\d.]+) ([\d.]+) ([\d.]+)\]");
        m.Success.Should().BeTrue($"widget rect for field '{name}'");
        float F(int i) => float.Parse(m.Groups[i].Value,
            System.Globalization.CultureInfo.InvariantCulture);
        return (F(1), F(2), F(3), F(4));
    }

    private static int FieldPageIndex(string pdf, string name)
    {
        Match widget = Regex.Match(pdf,
            @"(\d+) 0 obj\s*<< /Type /Annot /Subtype /Widget /FT /\w+ /T \(" +
            Regex.Escape(name) + @"\)");
        widget.Success.Should().BeTrue($"widget object for field '{name}'");
        string widgetId = widget.Groups[1].Value;

        var pages = Regex.Matches(pdf, @"(\d+) 0 obj\s*<< /Type /Page ");
        for (int i = 0; i < pages.Count; i++)
        {
            int start = pages[i].Index;
            int end = pdf.IndexOf("endobj", start, StringComparison.Ordinal);
            string pageObject = pdf.Substring(start, end - start);
            if (Regex.IsMatch(pageObject, @"/Annots \[[^\]]*\b" + widgetId + @" 0 R\b"))
                return i;
        }
        return -1;
    }
}
