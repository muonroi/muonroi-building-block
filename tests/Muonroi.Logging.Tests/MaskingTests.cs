namespace Muonroi.Logging.Tests;

using System;
using System.Diagnostics;
using System.Linq;
using Muonroi.Logging.Masking;
using Xunit;

public class MaskingTests
{
    private static readonly MLogMasker Masker = new(new MLogMaskingOptions());

    private static readonly string[] NonSensitive =
    [
        "TCI0912340001",
        "3f2504e0-4f89-11d3-9a0c-0305e82c3301",
        "1.2.3",
        "2026-12-14T10:00:00Z",
        "1234567812345678"
    ];

    private const string Jwt = "eyJhbGciOiJIUzI1NiJ9.eyJzdWIiOiIxMjM0NTY3ODkwIn0.SflKxwRJSMeKKF2QT4fwpM";

    [Fact]
    public void MaskValue_FullKey_IsMasked()
    {
        Assert.Equal("***", Masker.MaskValue("Password", "p@ss"));
        Assert.Equal("***", Masker.MaskValue("api_key", "k"));
        Assert.Equal("***", Masker.MaskValue("ClientSecret", 123));
    }

    [Fact]
    public void MaskValue_PartialKey_KeepsLast4()
    {
        Assert.Equal("***1111", Masker.MaskValue("CardNumber", "4111111111111111"));
    }

    [Fact]
    public void MaskValue_NonSensitiveKey_ScalarUnchanged()
    {
        Assert.Equal(42, Masker.MaskValue("OrderId", 42));
        Assert.Equal("bob", Masker.MaskValue("UserName", "bob"));
    }

    [Fact]
    public void MaskText_Jwt_Bearer_Email()
    {
        string bearer = Masker.MaskText("auth Bearer abcdefghijklmn");
        Assert.Contains("Bearer ***", bearer);
        Assert.DoesNotContain("abcdefghijklmn", bearer);

        Assert.Equal("token ***JWT*** end", Masker.MaskText($"token {Jwt} end"));
        Assert.Contains("***@***", Masker.MaskText("mail a.b@c.io"));
        Assert.DoesNotContain("a.b@c.io", Masker.MaskText("mail a.b@c.io"));
    }

    [Fact]
    public void MaskText_KeyValueAndJson()
    {
        Assert.Equal("pwd=***;user=bob", Masker.MaskText("pwd=abc;user=bob"));
        Assert.Equal("{\"token\":\"***\",\"id\":5}", Masker.MaskText("{\"token\":\"t1\",\"id\":5}"));
    }

    [Fact]
    public void MaskText_EscapedJsonInsideString_IsMasked()
    {
        string result = Masker.MaskText("{\"data\":\"{\\\"password\\\":\\\"p@ss\\\"}\"}");

        Assert.DoesNotContain("p@ss", result);
        Assert.Contains("\\\"password\\\"", result);
    }

    [Fact]
    public void MaskText_DoubleEscapedJson_IsMasked()
    {
        // A JSON string holding a JSON string holding JSON: the shape request logging produces.
        string result = Masker.MaskText("{\"Data\":\"{\\\"dto\\\":\\\"{\\\\\\\"Password\\\\\\\":\\\\\\\"p@ss\\\\\\\"}\\\"}\"}");

        Assert.DoesNotContain("p@ss", result);
    }

    [Fact]
    public void MaskText_UnicodeEscapedQuotes_IsMasked()
    {
        // System.Text.Json's default encoder writes a nested quote as ".
        Assert.DoesNotContain("p@ss", Masker.MaskText("{\"dto\":\"{\\u0022Password\\u0022:\\u0022p@ss\\u0022}\"}"));
        Assert.DoesNotContain("p@ss", Masker.MaskText("{\"Data\":\"{\\\"dto\\\":\\\"{\\\\u0022Password\\\\u0022:\\\\u0022p@ss\\\\u0022}\\\"}\"}"));
        Assert.DoesNotContain("p@ss", Masker.MaskText("\\u0022Password\\u0022:\\u0022p@ss\\u0022"));
    }

    [Fact]
    public void MaskText_LuhnCard_IsMasked()
    {
        string result = Masker.MaskText("card 4111111111111111 ok");

        Assert.Contains("****1111", result);
        Assert.DoesNotContain("4111111111111111", result);
    }

    [Fact]
    public void MaskText_NonSensitiveIdentifiers_Unchanged()
    {
        foreach (string value in NonSensitive)
        {
            Assert.Equal(value, Masker.MaskText(value));
        }
    }

    [Fact]
    public void MaskText_AlreadyMasked_IsIdempotent()
    {
        string[] inputs =
        [
            .. NonSensitive,
            "auth Bearer abcdefghijklmn",
            $"token {Jwt} end",
            "mail a.b@c.io",
            "pwd=abc;user=bob",
            "{\"token\":\"t1\",\"id\":5}",
            "{\"data\":\"{\\\"password\\\":\\\"p@ss\\\"}\"}",
            "card 4111111111111111 ok",
            "{\"email\":\"a.b@c.io\",\"phone\":\"0912345678\"}"
        ];

        foreach (string input in inputs)
        {
            string once = Masker.MaskText(input);
            Assert.Equal(once, Masker.MaskText(once));
        }
    }

    [Fact]
    public void MaskText_HugeAdversarialInput_TerminatesFailClosed()
    {
        string input = string.Concat(Enumerable.Repeat("a.", 500_000));
        var watch = Stopwatch.StartNew();

        string result = Masker.MaskText(input);

        watch.Stop();
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(10), $"took {watch.Elapsed}");
        Assert.True(result == input || result == MLogMasker.MaskingFailed);
    }

    [Fact]
    public void MaskText_ContentDisabled_ReturnsInput()
    {
        var masker = new MLogMasker(new MLogMaskingOptions { MaskContent = false });

        Assert.Equal("pwd=abc", masker.MaskText("pwd=abc"));
        Assert.Equal("***", masker.MaskValue("password", "abc"));
    }

    [Fact]
    public void IsSensitiveKey_SuffixMatchForLongKeys()
    {
        Assert.True(Masker.IsSensitiveKey("newPassword", out bool partial));
        Assert.False(partial);
        Assert.True(Masker.IsSensitiveKey("customer-email", out partial));
        Assert.True(partial);
        Assert.False(Masker.IsSensitiveKey("shipping", out _));
        Assert.False(Masker.IsSensitiveKey("tokenizerName", out _));
    }
}
