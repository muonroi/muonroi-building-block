using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace Muonroi.Pdf.Tests.Writer;

/// <summary>
/// AcroForm fillable fields (text/check box/radio/drop-down) emitted as real
/// widget annotations + catalog /AcroForm, composing with the signature field.
/// Assertions are structural: field dictionaries are uncompressed in buffered mode.
/// </summary>
[Collection(PdfRenderCollection.Name)]
public sealed class PdfAcroFormTests
{
    private const string Html =
        "<html><body><h1>Phiếu đăng ký</h1><p>Điền thông tin bên dưới.</p>" +
        "<p style=\"page-break-before:always;\">Trang hai</p></body></html>";

    private static PdfFormField[] SampleFields() => new[]
    {
        PdfFormField.Text("customer_name", 0, 36, 120, 220, 20,
            defaultValue: "Nguyen Van A", required: true, maxLength: 50,
            tooltip: "Họ tên khách hàng"),
        PdfFormField.Text("notes", 0, 36, 150, 220, 44, multiline: true, readOnly: true),
        PdfFormField.CheckBox("agree", 0, 36, 210, isChecked: true, required: true),
        PdfFormField.CheckBox("newsletter", 0, 36, 235),
        PdfFormField.Radio("payment", "cash", 0, 36, 265, selectedExportValue: "card"),
        PdfFormField.Radio("payment", "card", 0, 70, 265),
        PdfFormField.Radio("payment", "transfer", 0, 104, 265),
        PdfFormField.DropDown("province", new[] { "Ha Noi", "Da Nang", "Ho Chi Minh" },
            1, 36, 120, 180, 20, defaultValue: "Da Nang", readOnly: true),
    };

    [Fact]
    public async Task FormFields_EmitAcroFormWithAllFieldTypes()
    {
        (byte[] pdf, PdfRenderResult meta) = await MPdf.RenderToBytesAsync(
            Html, new PdfRenderOptions { FormFields = SampleFields() });

        meta.PageCount.Should().Be(2);
        string text = Encoding.Latin1.GetString(pdf);

        // Catalog AcroForm with every top-level field (radio group counts once).
        text.Should().Contain("/AcroForm << /Fields [");
        text.Should().NotContain("/NeedAppearances"); // AP streams are pre-generated
        text.Should().Contain("/DR << /Font << /Helv");
        text.Should().NotContain("/JavaScript");
        text.Should().NotContain("/SigFlags"); // no signature requested

        // Text field: type, name, default+current value, required flag (bit 2), MaxLen.
        text.Should().Contain("/Subtype /Widget /FT /Tx");
        text.Should().Contain("/T (customer_name)");
        text.Should().Contain("/V (Nguyen Van A) /DV (Nguyen Van A)");
        text.Should().Contain("/Ff 2");
        text.Should().Contain("/MaxLen 50");
        text.Should().Contain("/DA (/Helv 11.00 Tf 0 g)");

        // Multiline + read-only text: Ff = multiline (4096) | read-only (1).
        text.Should().Contain("/T (notes)");
        text.Should().Contain("/Ff 4097");

        // Check boxes: checked (required flag) vs unchecked.
        text.Should().Contain("/FT /Btn");
        text.Should().Contain("/T (agree)");
        text.Should().Contain("/V /Yes /DV /Yes /AS /Yes");
        text.Should().Contain("/T (newsletter)");
        text.Should().Contain("/V /Off /DV /Off /AS /Off");
        // On/off appearance states.
        text.Should().Contain("/AP << /N << /Yes ");
        text.Should().Contain("/Off ");

        // Radio group: parent field with radio flag (32768), kids, selected value.
        text.Should().Contain("/FT /Btn /T (payment)");
        text.Should().Contain("/Ff 32768 /V /card /DV /card /Kids [");
        text.Should().Contain("/AS /card");
        text.Should().Contain("/AP << /N << /cash ");
        text.Should().Contain("/Parent ");

        // Drop-down: choice type, combo flag (131072) | read-only (1), options, default.
        text.Should().Contain("/FT /Ch");
        text.Should().Contain("/T (province)");
        text.Should().Contain("/Ff 131073");
        text.Should().Contain("/Opt [ (Ha Noi) (Da Nang) (Ho Chi Minh) ]");
        text.Should().Contain("/V (Da Nang) /DV (Da Nang) /TI 1");

        // Widgets are page annotations on both pages.
        Regex.Matches(text, "/Annots \\[").Count.Should().Be(2);
        Regex.Matches(text, "/Subtype /Widget").Count.Should().Be(8);
    }

    [Fact]
    public async Task TextField_VietnameseDefault_AppearanceUsesEmbeddedFontNotQuestionMarks()
    {
        // 'ễ'/'ă' do not occur in the HTML: their glyphs must be threaded into the
        // font subset from the field default value, or the appearance would fall
        // back to Helvetica/WinAnsi and render '?'.
        (byte[] pdf, _) = await MPdf.RenderToBytesAsync(
            "<html><body><h1>Phiếu đăng ký</h1></body></html>",
            new PdfRenderOptions
            {
                FormFields = new[]
                {
                    PdfFormField.Text("customer_name", 0, 36, 120, 220, 20,
                        defaultValue: "Nguyễn Văn A"),
                },
            });

        string streams = DecompressStreams(pdf);
        streams.Should().NotContain("Nguy?n");
        streams.Should().Contain(" Tj"); // appearance text drawn with embedded CID font
        // /V carries the full Unicode value as UTF-16BE hex.
        Encoding.Latin1.GetString(pdf).Should().Contain("/V <FEFF");
    }

    private static string DecompressStreams(byte[] pdf)
    {
        var sb = new StringBuilder();
        int pos = 0;
        while (true)
        {
            int start = IndexOf(pdf, "stream\n", pos);
            if (start < 0) break;
            start += "stream\n".Length;
            int end = IndexOf(pdf, "\nendstream", start);
            if (end < 0) break;
            try
            {
                using var input = new MemoryStream(pdf, start, end - start);
                using var zlib = new System.IO.Compression.ZLibStream(
                    input, System.IO.Compression.CompressionMode.Decompress);
                using var output = new MemoryStream();
                zlib.CopyTo(output);
                sb.Append(Encoding.Latin1.GetString(output.ToArray())).Append('\n');
            }
            catch (InvalidDataException)
            {
                // Not a zlib stream — skip.
            }
            pos = end + 1;
        }
        return sb.ToString();
    }

    private static int IndexOf(byte[] haystack, string needle, int from)
    {
        byte[] bytes = Encoding.ASCII.GetBytes(needle);
        for (int i = from; i + bytes.Length <= haystack.Length; i++)
        {
            bool match = true;
            for (int j = 0; j < bytes.Length; j++)
                if (haystack[i + j] != bytes[j]) { match = false; break; }
            if (match) return i;
        }
        return -1;
    }

    [Fact]
    public async Task NoFormFields_OutputHasNoAcroForm()
    {
        (byte[] pdf, _) = await MPdf.RenderToBytesAsync(Html, new PdfRenderOptions());
        Encoding.Latin1.GetString(pdf).Should().NotContain("/AcroForm");
    }

    [Fact]
    public async Task FormFields_StreamingMode_StillEmitsWidgets()
    {
        (byte[] pdf, PdfRenderResult meta) = await MPdf.RenderToBytesAsync(
            Html, new PdfRenderOptions
            {
                WriterMode = PdfWriterMode.Streaming,
                FormFields = SampleFields(),
            });
        meta.PageCount.Should().Be(2);
        string text = Encoding.Latin1.GetString(pdf);
        text.Should().Contain("/AcroForm");
        text.Should().Contain("/T (customer_name)");
        text.Should().Contain("%%EOF");
    }

    [Fact]
    public async Task FormFields_WithEncryption_StringsAreEncrypted()
    {
        (byte[] pdf, _) = await MPdf.RenderToBytesAsync(
            Html, new PdfRenderOptions
            {
                Encryption = new PdfEncryptionOptions
                {
                    UserPassword = "user-pass",
                    OwnerPassword = "owner-pass",
                    Permissions = PdfPermissions.Print | PdfPermissions.FillForms,
                },
                FormFields = SampleFields(),
            });
        string text = Encoding.Latin1.GetString(pdf);
        text.Should().Contain("/AcroForm");
        text.Should().Contain("/FT /Tx");
        // Field name/value strings must not leak in plaintext under encryption.
        text.Should().NotContain("(customer_name)");
        text.Should().NotContain("(Nguyen Van A)");
    }

    [Fact]
    public async Task FormFields_PdfA2b_OmitsNeedAppearances()
    {
        (byte[] pdf, _) = await MPdf.RenderToBytesAsync(
            Html, new PdfRenderOptions
            {
                Conformance = PdfAConformance.PdfA2b,
                FormFields = SampleFields(),
            });
        string text = Encoding.Latin1.GetString(pdf);
        text.Should().Contain("/AcroForm");
        text.Should().NotContain("/NeedAppearances");
    }

    [Fact]
    public async Task FormFields_WithSignature_ShareOneAcroForm()
    {
        using var rsa = RSA.Create(2048);
        var req = new CertificateRequest(
            "CN=Muonroi Form Signer", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using X509Certificate2 cert = req.CreateSelfSigned(
            DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(1));
        byte[] pfx = cert.Export(X509ContentType.Pfx, "form-pfx-pwd");

        (byte[] pdf, _) = await MPdf.RenderToBytesAsync(
            Html, new PdfRenderOptions
            {
                Signature = new PdfSignatureOptions
                {
                    CertificatePfxBytes = pfx,
                    CertificatePassword = "form-pfx-pwd",
                    FieldName = "Signature1",
                },
                FormFields = SampleFields(),
            });

        string text = Encoding.Latin1.GetString(pdf);
        Regex.Matches(text, "/AcroForm").Count.Should().Be(1);
        text.Should().Contain("/SigFlags 3");
        text.Should().Contain("/FT /Sig");
        text.Should().Contain("/T (customer_name)");
    }

    [Theory]
    [InlineData("duplicate")]
    [InlineData("dropdown-default")]
    [InlineData("page-range")]
    [InlineData("radio-export")]
    [InlineData("dotted-name")]
    [InlineData("checkbox-value")]
    public async Task InvalidFormFields_ThrowPdfFormatException(string scenario)
    {
        PdfFormField[] fields = scenario switch
        {
            "duplicate" => new[]
            {
                PdfFormField.Text("a", 0, 0, 0),
                PdfFormField.Text("a", 0, 0, 30),
            },
            "dropdown-default" => new[]
            {
                PdfFormField.DropDown("d", new[] { "x" }, 0, 0, 0, defaultValue: "y"),
            },
            "page-range" => new[] { PdfFormField.Text("a", 5, 0, 0) },
            "radio-export" => new[]
            {
                PdfFormField.Radio("r", "one", 0, 0, 0),
                PdfFormField.Radio("r", "one", 0, 30, 0),
            },
            "dotted-name" => new[] { PdfFormField.Text("customer.name", 0, 0, 0) },
            _ => new[] { PdfFormField.Text("a", 0, 0, 0) with
                { Type = PdfFormFieldType.CheckBox, DefaultValue = "maybe" } },
        };

        Func<Task> act = () => MPdf.RenderToBytesAsync(
            Html, new PdfRenderOptions { FormFields = fields });
        PdfFormatException ex = (await act.Should().ThrowAsync<PdfFormatException>()).Which;
        ex.RuleId.Should().StartWith("FORM-");
    }
}
