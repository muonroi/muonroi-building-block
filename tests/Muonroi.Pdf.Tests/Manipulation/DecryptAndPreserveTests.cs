using Muonroi.Pdf.Abstractions.Exceptions;
using Muonroi.Pdf.Abstractions.Manipulation;
using Muonroi.Pdf.Manipulation;

namespace Muonroi.Pdf.Tests.Manipulation;

/// <summary>
/// 1.2.0 manipulation: Standard-handler decryption (fixtures generated with
/// pikepdf/qpdf, see TestResources/Manipulation/PROVENANCE.md), merge
/// preservation of outlines/links/AcroForm/named destinations, and deeper
/// redaction (vector/image removal).
/// </summary>
public sealed class DecryptAndPreserveTests
{
    private static byte[] Fixture(string name)
    {
        var asm = typeof(DecryptAndPreserveTests).Assembly;
        string resource = asm.GetManifestResourceNames()
            .Single(n => n.EndsWith(name, StringComparison.Ordinal));
        using var stream = asm.GetManifestResourceStream(resource)!;
        using var ms = new MemoryStream();
        stream.CopyTo(ms);
        return ms.ToArray();
    }

    private static string Latin1(byte[] pdf) => Encoding.Latin1.GetString(pdf);

    // ---- Decryption: external oracle fixtures (user-pw / owner-pw) ----

    [Theory]
    [InlineData("secret-rc4-40-r2.pdf")]
    [InlineData("secret-rc4-128-r3.pdf")]
    [InlineData("secret-rc4-128-r4.pdf")]
    [InlineData("secret-aes128-r4.pdf")]
    [InlineData("secret-aes128-cleartext-metadata.pdf")]
    [InlineData("secret-aes256-r5.pdf")]
    [InlineData("secret-aes256-r6.pdf")]
    public async Task Decrypt_OracleFixture_UserAndOwnerPassword(string fixture)
    {
        byte[] pdf = Fixture(fixture);

        var locked = PdfManipulator.Inspect(pdf);
        locked.IsEncrypted.Should().BeTrue();
        locked.PageCount.Should().Be(0);

        var info = PdfManipulator.Inspect(pdf, new PdfOpenOptions { Password = "user-pw" });
        info.IsEncrypted.Should().BeTrue();
        info.PageCount.Should().Be(2);
        info.Title.Should().Be("Secret Alpha");

        var byOwner = await PdfManipulator.ExtractTextAsync(pdf,
            new PdfOpenOptions { OwnerPassword = "owner-pw" });
        byOwner[0].Should().Contain("Secret Alpha page 1");
        byOwner[1].Should().Contain("Secret Alpha page 2");

        // A password supplied as "user" is also tried as owner and vice versa.
        var swapped = await PdfManipulator.ExtractTextAsync(pdf,
            new PdfOpenOptions { Password = "owner-pw" });
        swapped[0].Should().Contain("Secret Alpha");

        var wrong = async () => await PdfManipulator.ExtractTextAsync(pdf,
            new PdfOpenOptions { Password = "not-the-password" });
        (await wrong.Should().ThrowAsync<PdfSecurityException>())
            .Which.RuleId.Should().Be("manipulation.wrong-password");

        var noPassword = async () => await PdfManipulator.MergeAsync([pdf]);
        (await noPassword.Should().ThrowAsync<PdfSecurityException>())
            .Which.RuleId.Should().Be("manipulation.encrypted");
    }

    [Fact]
    public async Task Decrypt_EmptyUserPassword_OpensAutomatically()
    {
        byte[] pdf = Fixture("secret-empty-user-r6.pdf");
        var info = PdfManipulator.Inspect(pdf);
        info.IsEncrypted.Should().BeTrue();
        info.PageCount.Should().Be(2);
        var texts = await PdfManipulator.ExtractTextAsync(pdf);
        texts[0].Should().Contain("Secret Alpha");
        byte[] merged = await PdfManipulator.MergeAsync([pdf, Fixture("secret-plain.pdf")]);
        PdfManipulator.Inspect(merged).IsEncrypted.Should().BeFalse();
        PdfManipulator.Inspect(merged).PageCount.Should().Be(4);
    }

    [Theory]
    [InlineData(PdfEncryptionAlgorithm.Aes128)]
    [InlineData(PdfEncryptionAlgorithm.Aes256)]
    public async Task Decrypt_OwnWriter_AllOperations(PdfEncryptionAlgorithm algorithm)
    {
        (byte[] pdf, _) = await MPdf.RenderToBytesAsync(
            "<html><body><h1>Locked Doc</h1><p>page one</p>" +
            "<div style='page-break-after:always'></div><p>page two</p></body></html>",
            new PdfRenderOptions
            {
                Encryption = new PdfEncryptionOptions
                {
                    Algorithm = algorithm,
                    UserPassword = "open-sesame",
                    OwnerPassword = "master-key",
                },
            });
        var user = new PdfOpenOptions { Password = "open-sesame" };
        var owner = new PdfOpenOptions { OwnerPassword = "master-key" };

        PdfManipulator.Inspect(pdf, user).PageCount.Should().BeGreaterThanOrEqualTo(1);
        (await PdfManipulator.ExtractTextAsync(pdf, owner))[0].Should().Contain("Locked Doc");

        byte[] plain = Fixture("secret-plain.pdf");
        byte[] merged = await PdfManipulator.MergeAsync([pdf, plain],
            [user, null]);
        PdfManipulator.Inspect(merged).IsEncrypted.Should().BeFalse();

        var parts = await PdfManipulator.SplitAsync(pdf,
            [PdfPageRange.Single(1)], user);
        PdfManipulator.Inspect(parts[0]).PageCount.Should().Be(1);

        byte[] extracted = await PdfManipulator.ExtractPagesAsync(pdf, [0], owner);
        PdfManipulator.Inspect(extracted).PageCount.Should().Be(1);

        byte[] redacted = await PdfManipulator.RedactAsync(pdf,
            [new PdfRedactionRegion(0, new PdfRect(0, 0, 2000, 2000))],
            options: null, openOptions: user);
        (await PdfManipulator.ExtractTextAsync(redacted))[0]
            .Should().NotContain("Locked Doc");

        byte[] stamped = await PdfManipulator.OverlayAsync(pdf, pdf,
            new PdfOverlayOptions { Scale = 0.5 }, user, owner);
        PdfManipulator.Inspect(stamped).IsEncrypted.Should().BeFalse();
    }

    [Fact]
    public async Task Decrypt_PerInputOptionsCountMismatch_Throws()
    {
        byte[] pdf = Fixture("secret-plain.pdf");
        var act = async () => await PdfManipulator.MergeAsync([pdf, pdf],
            [new PdfOpenOptions { Password = "x" }]);
        await act.Should().ThrowAsync<PdfFormatException>();
    }

    [Fact]
    public void Decrypt_UnsupportedHandler_InspectReports_MergeThrows()
    {
        byte[] pdf = RawPdf(
        [
            "<< /Type /Catalog /Pages 2 0 R >>",
            "<< /Type /Pages /Kids [3 0 R] /Count 1 >>",
            "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 612 792] >>",
        ],
            encrypt: "<< /Filter /PubSec /V 4 /R 4 /Length 128 " +
                     "/O <00112233445566778899aabbccddeeff00112233445566778899aabbccddeeff> " +
                     "/U <00112233445566778899aabbccddeeff00112233445566778899aabbccddeeff> /P -4 >>");
        PdfManipulator.Inspect(pdf).IsEncrypted.Should().BeTrue();
        var act = async () => await PdfManipulator.MergeAsync([pdf],
            new PdfOpenOptions { Password = "whatever" });
        act.Should().ThrowAsync<PdfSecurityException>();
    }

    [Fact]
    public async Task Decrypt_CorruptAndOversizedPassword_ThrowTyped()
    {
        byte[] pdf = Fixture("secret-aes256-r6.pdf");
        byte[] truncated = pdf[..(pdf.Length / 2)];
        var act = async () => await PdfManipulator.ExtractTextAsync(truncated,
            new PdfOpenOptions { Password = "user-pw" });
        await act.Should().ThrowAsync<PdfException>();

        var longPassword = async () => await PdfManipulator.ExtractTextAsync(pdf,
            new PdfOpenOptions { Password = new string('x', 5000) });
        (await longPassword.Should().ThrowAsync<PdfSecurityException>())
            .Which.RuleId.Should().Be("manipulation.password-too-long");
    }

    // ---- Merge preservation ----

    [Fact]
    public async Task Merge_PreservesOutlinesLinksFormAndNamedDests()
    {
        byte[] merged = await PdfManipulator.MergeAsync(
            [Fixture("merge-a.pdf"), Fixture("merge-b.pdf")]);
        PdfManipulator.Inspect(merged).PageCount.Should().Be(4);
        var texts = await PdfManipulator.ExtractTextAsync(merged);
        texts[0].Should().Contain("Alpha page 1");
        texts[1].Should().Contain("Alpha page 2");
        texts[2].Should().Contain("Beta page 1");
        texts[3].Should().Contain("Beta page 2");

        string raw = Latin1(merged);
        // Outlines from both inputs, in order.
        raw.Should().Contain("/Outlines").And.Contain("/UseOutlines");
        raw.Should().Contain("(Alpha Chapter 1)").And.Contain("(Alpha Section 1.1)")
            .And.Contain("(Alpha Chapter 2)")
            .And.Contain("(Beta Chapter 1)").And.Contain("(Beta Section 1.1)")
            .And.Contain("(Beta Chapter 2)");
        raw.IndexOf("Alpha Chapter 1", StringComparison.Ordinal)
            .Should().BeLessThan(raw.IndexOf("Beta Chapter 1", StringComparison.Ordinal));
        // AcroForm: first doc keeps names, second is renamed deterministically.
        raw.Should().Contain("/AcroForm");
        raw.Should().Contain("(customer)").And.Contain("(customer \\(2\\))")
            .And.Contain("(notes)").And.Contain("(notes \\(2\\))");
        raw.Should().Contain("(Alpha Customer)").And.Contain("(Beta Customer)")
            .And.Contain("(Alpha notes)").And.Contain("(Beta notes)");
        // Named destinations merged with collision rename; URI links kept.
        raw.Should().Contain("(chapter1)").And.Contain("(chapter1 \\(2\\))");
        raw.Should().Contain("https://example.com/alpha")
            .And.Contain("https://example.com/beta");
        raw.Should().Contain("/Subtype /Link").And.Contain("/Subtype /Widget");
    }

    [Fact]
    public async Task Merge_OfMerged_RenamesAgainDeterministically()
    {
        byte[] merged = await PdfManipulator.MergeAsync(
            [Fixture("merge-a.pdf"), Fixture("merge-b.pdf")]);
        byte[] again = await PdfManipulator.MergeAsync([merged, Fixture("merge-a.pdf")]);
        PdfManipulator.Inspect(again).PageCount.Should().Be(6);
        string raw = Latin1(again);
        raw.Should().Contain("(customer \\(3\\))").And.Contain("(chapter1 \\(3\\))");
        raw.Should().Contain("(Alpha Chapter 1)").And.Contain("(Beta Chapter 1)");
    }

    [Fact]
    public async Task ExtractPages_DropsOutlinesAndLinksToExcludedPages()
    {
        // Page 2 only: Chapter 1 (page 1) drops, its child is promoted;
        // the direct link back to page 1 is dropped; form values survive
        // even though their widgets were on page 1.
        byte[] extracted = await PdfManipulator.ExtractPagesAsync(
            Fixture("merge-a.pdf"), [1]);
        PdfManipulator.Inspect(extracted).PageCount.Should().Be(1);
        string raw = Latin1(extracted);
        raw.Should().NotContain("(Alpha Chapter 1)");
        raw.Should().Contain("(Alpha Section 1.1)").And.Contain("(Alpha Chapter 2)");
        raw.Should().NotContain("/Subtype /Link");
        raw.Should().Contain("(chapter1)"); // named dest targets page 2
        raw.Should().Contain("(Alpha Customer)");
    }

    [Fact]
    public async Task Split_PreservesStructurePerPart()
    {
        var parts = await PdfManipulator.SplitAsync(Fixture("merge-a.pdf"),
            [PdfPageRange.Single(1), PdfPageRange.Single(2)]);
        Latin1(parts[0]).Should().Contain("(Alpha Chapter 1)");
        Latin1(parts[0]).Should().NotContain("(Alpha Chapter 2)");
        Latin1(parts[1]).Should().Contain("(Alpha Chapter 2)");
    }

    // ---- Redaction depth ----

    [Fact]
    public async Task Redact_RemovesVectorAndImageContentInRegion()
    {
        byte[] pdf = RedactionSample();
        // Top-left rects: red vector at PDF (72,600,200x50), image at (400,600,100x100).
        byte[] redacted = await PdfManipulator.RedactAsync(pdf,
        [
            new PdfRedactionRegion(0, new PdfRect(72, 792 - 650, 200, 50)),
            new PdfRedactionRegion(0, new PdfRect(400, 792 - 700, 100, 100)),
            new PdfRedactionRegion(0, new PdfRect(0, 0, 612, 120)),
        ]);

        var reader = PdfDocumentReader.Open(redacted, new PdfManipulationLimits());
        string content = Encoding.Latin1.GetString(
            ContentStreamParser.PageContent(reader, reader.Pages[0]));
        content.Should().NotContain("rg 72 600 200 50 re"); // red path+paint removed (black box remains)
        content.Should().Contain("72 400 200 50 re");    // blue fill outside region kept
        content.Should().NotContain("/Im1 Do");        // image placement removed
        content.Should().NotContain("ActualText");     // marked-content text stripped
        content.Should().NotContain("SecretActual");
        Latin1(redacted).Should().NotContain("IMAGEDATAMARKER"); // image bytes gone

        var texts = await PdfManipulator.ExtractTextAsync(redacted);
        texts[0].Should().NotContain("SecretText");
        texts[0].Should().Contain("KeepText");
    }

    [Fact]
    public async Task Redact_ScrubsOutlinesAndFormByDefault_KeepsWhenOptedOut()
    {
        byte[] pdf = Fixture("merge-a.pdf");
        var regions = new[] { new PdfRedactionRegion(0, new PdfRect(0, 0, 100, 100)) };

        byte[] scrubbed = await PdfManipulator.RedactAsync(pdf, regions);
        Latin1(scrubbed).Should().NotContain("(Alpha Chapter 1)");
        Latin1(scrubbed).Should().NotContain("(Alpha Customer)");

        byte[] kept = await PdfManipulator.RedactAsync(pdf, regions,
            new PdfRedactOptions { ScrubMetadata = false });
        Latin1(kept).Should().Contain("(Alpha Chapter 1)");
        Latin1(kept).Should().Contain("(Alpha Customer)");
    }

    // ---- Raw PDF helpers ----

    private static byte[] RedactionSample()
    {
        string content =
            "1 0 0 rg 72 600 200 50 re f\n" +
            "0 0 1 rg 72 400 200 50 re f\n" +
            "q 100 0 0 100 400 600 cm /Im1 Do Q\n" +
            "/Span << /ActualText (SecretActual) >> BDC\n" +
            "BT /F1 20 Tf 72 720 Td (SecretText) Tj ET\n" +
            "EMC\n" +
            "BT /F1 20 Tf 72 300 Td (KeepText) Tj ET\n";
        string imageData = "IMAGEDATAMARKER" + new string('x', 64);
        return RawPdf(
            "<< /Type /Catalog /Pages 2 0 R >>",
            "<< /Type /Pages /Kids [3 0 R] /Count 1 >>",
            "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 612 792] " +
            "/Resources << /Font << /F1 4 0 R >> /XObject << /Im1 5 0 R >> >> " +
            "/Contents 6 0 R >>",
            "<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica /Encoding /WinAnsiEncoding >>",
            $"<< /Type /XObject /Subtype /Image /Width 4 /Height 4 /ColorSpace /DeviceRGB " +
            $"/BitsPerComponent 8 /Length {imageData.Length} >>\nstream\n{imageData}\nendstream",
            $"<< /Length {content.Length} >>\nstream\n{content}endstream");
    }

    private static byte[] RawPdf(params string[] objects) => RawPdf(objects, encrypt: null);

    private static byte[] RawPdf(string[] objects, string? encrypt)
    {
        var sb = new StringBuilder("%PDF-1.7\n");
        var offsets = new List<int>();
        for (int i = 0; i < objects.Length; i++)
        {
            offsets.Add(sb.Length);
            sb.Append($"{i + 1} 0 obj\n{objects[i]}\nendobj\n");
        }
        int xref = sb.Length;
        sb.Append($"xref\n0 {objects.Length + 1}\n0000000000 65535 f \n");
        foreach (int offset in offsets)
            sb.Append($"{offset:D10} 00000 n \n");
        sb.Append($"trailer\n<< /Size {objects.Length + 1} /Root 1 0 R");
        if (encrypt is not null)
            sb.Append($" /Encrypt {encrypt} /ID [<0123456789abcdef0123456789abcdef>" +
                      "<0123456789abcdef0123456789abcdef>]");
        sb.Append($" >>\nstartxref\n{xref}\n%%EOF\n");
        return Encoding.Latin1.GetBytes(sb.ToString());
    }
}
