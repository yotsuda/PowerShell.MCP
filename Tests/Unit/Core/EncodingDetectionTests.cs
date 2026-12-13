using System.Text;
using PowerShell.MCP.Cmdlets;
using Xunit;

namespace PowerShell.MCP.Tests.Unit.Core;

/// <summary>
/// Encoding detection must prefer valid UTF-8 over a charset guess: a guess of
/// windows-1252 for a UTF-8 file makes an edit cmdlet write the file back in
/// that code page, and the text the edit added is then not UTF-8.
/// </summary>
public class EncodingDetectionTests
{
    [Fact]
    public void ValidUtf8WithSparseNonAscii_IsUtf8()
    {
        var text = new string('a', 17000) + " — 💡 " + new string('b', 100);
        var bytes = new UTF8Encoding(false).GetBytes(text);
        var encoding = FileMetadataHelper.DetectEncodingFromBytes(bytes, bytes.Length);
        Assert.Equal(65001, encoding.CodePage);
        Assert.Empty(encoding.GetPreamble());
    }

    [Fact]
    public void Utf8SampleCutInsideAMultiByteSequence_IsStillUtf8()
    {
        var bytes = new UTF8Encoding(false).GetBytes(new string('a', 100) + "日本語");
        var encoding = FileMetadataHelper.DetectEncodingFromBytes(bytes, bytes.Length - 1);
        Assert.Equal(65001, encoding.CodePage);
    }

    [Fact]
    public void PureAscii_IsUtf8()
    {
        var bytes = Encoding.ASCII.GetBytes(new string('a', 100));
        var encoding = FileMetadataHelper.DetectEncodingFromBytes(bytes, bytes.Length);
        Assert.Equal(65001, encoding.CodePage);
    }

    [Fact]
    public void ShortUtf8WithEmoji_IsUtf8()
    {
        var bytes = new UTF8Encoding(false).GetBytes("一行目\tタブ\n二行目 😀\n三行目\n");
        var encoding = FileMetadataHelper.DetectEncodingFromBytes(bytes, bytes.Length);
        Assert.Equal(65001, encoding.CodePage);
    }

    [Fact]
    public void CompleteTextEndingInALatin1Byte_IsNotUtf8()
    {
        byte[] bytes = [0x63, 0x61, 0x66, 0xE9];
        var encoding = FileMetadataHelper.DetectEncodingFromBytes(bytes, bytes.Length);
        Assert.NotEqual(65001, encoding.CodePage);
    }

    [Fact]
    public void NonAsciiPastTheFirst64KB_DecidesTheEncoding()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        var path = Path.Combine(Path.GetTempPath(), $"pwshmcp-late-{Guid.NewGuid():N}.txt");
        try
        {
            var head = string.Concat(Enumerable.Repeat("plain ascii line\n", 9000));
            File.WriteAllText(path, head + "日本語のテストの行です。もう少し長く書いておきます。\n", Encoding.GetEncoding(932));
            Assert.Equal(932, EncodingHelper.DetectEncoding(path).CodePage);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void AFileAnotherProcessIsWriting_CanBeRead()
    {
        var path = Path.Combine(Path.GetTempPath(), $"pwshmcp-open-{Guid.NewGuid():N}.log");
        try
        {
            using (var log = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.ReadWrite))
            {
                log.Write(new UTF8Encoding(false).GetBytes("ログ\n"));
                log.Flush();
                Assert.Equal(65001, TextFileUtility.DetectFileMetadata(path).Encoding.CodePage);
            }
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void Explain_NamesTheCharacterTheEncodingCannotHold()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        var sjis = EncodingHelper.Strict(Encoding.GetEncoding(932));
        var ex = Assert.Throws<EncoderFallbackException>(() => sjis.GetBytes("😀"));
        var explained = EncodingHelper.Explain(ex, "a.txt");
        Assert.Contains("😀", explained.Message);
        Assert.Contains("Nothing was written", explained.Message);
    }

    [Fact]
    public void ShiftJis_IsNotMistakenForUtf8()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        var bytes = Encoding.GetEncoding(932).GetBytes("日本語のテキストです。" + new string('a', 50));
        var encoding = FileMetadataHelper.DetectEncodingFromBytes(bytes, bytes.Length);
        Assert.NotEqual(65001, encoding.CodePage);
    }
}