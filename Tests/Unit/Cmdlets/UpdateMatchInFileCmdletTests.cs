using System.Text;
using Xunit;
using PowerShell.MCP.Cmdlets;

namespace PowerShell.MCP.Tests.Unit.Cmdlets;

public class UpdateMatchInFileCmdletTests : IDisposable
{
    private readonly string _testFile;

    public UpdateMatchInFileCmdletTests()
    {
        _testFile = Path.GetTempFileName();
        File.WriteAllLines(_testFile, new[] { "Hello World", "Test Line" });
    }

    public void Dispose()
    {
        if (File.Exists(_testFile)) File.Delete(_testFile);
    }

    [Fact]
    public void Constructor_CreatesValidInstance()
    {
        var cmdlet = new UpdateMatchInFileCmdlet();
        Assert.NotNull(cmdlet);
        Assert.IsAssignableFrom<TextFileCmdletBase>(cmdlet);
    }

    [Fact]
    public void Path_SetValue_StoresCorrectly()
    {
        var cmdlet = new UpdateMatchInFileCmdlet();
        cmdlet.Path = ["test.txt"];
        Assert.NotNull(cmdlet.Path);
    }

    [Fact]
    public void Pattern_SetValue_StoresCorrectly()
    {
        var cmdlet = new UpdateMatchInFileCmdlet();
        cmdlet.Pattern = @"\d+";
        Assert.Equal(@"\d+", cmdlet.Pattern);
    }

    [Fact]
    public void Replacement_SetValue_StoresCorrectly()
    {
        var cmdlet = new UpdateMatchInFileCmdlet
        {
            Replacement = "replaced"
        };
        Assert.Equal("replaced", cmdlet.Replacement);
    }

    [Fact]
    public void EncodingHelper_TakesAsciiForUtf8()
    {
        // Arrange: Create ASCII file
        var testFile = Path.GetTempFileName();
        File.WriteAllText(testFile, "Line 1\nLine 2\nLine 3", Encoding.ASCII);

        try
        {
            // Act: Detect encoding
            var encoding = EncodingHelper.DetectEncoding(testFile);

            // Assert: UTF-8, so that non-ASCII text can be added without '?'
            Assert.Equal(65001, encoding.CodePage);
        }
        finally
        {
            if (File.Exists(testFile)) File.Delete(testFile);
        }
    }

    [Theory]
    [InlineData("utf8nobom")]
    [InlineData("utf8NoBOM")]
    [InlineData("utf-8nobom")]
    [InlineData("utf-8-nobom")]
    [InlineData("utf8-nobom")]
    public void EncodingHelper_GetEncoding_Utf8NoBomAliases_ReturnsUtf8WithoutBom(string encodingName)
    {
        // Arrange: Create a temp file for GetEncoding to use
        var tempFile = Path.GetTempFileName();
        try
        {
            File.WriteAllText(tempFile, "test");

            // Act: Get encoding with utf8nobom alias
            var encoding = EncodingHelper.GetEncoding(tempFile, encodingName);

            // Assert: Should be UTF-8 without BOM
            Assert.IsType<UTF8Encoding>(encoding);
            Assert.Empty(encoding.GetPreamble()); // No BOM
        }
        finally
        {
            if (File.Exists(tempFile))
                File.Delete(tempFile);
        }
    }

    [Fact]
    public void EncodingHelper_GetEncoding_Gb18030_DoesNotCollapseToGb2312()
    {
        // Skip if GB18030 is not available (e.g., in .NET 9 without CodePages provider).
        // In production this DLL runs inside pwsh, which registers the provider on startup.
        try
        {
            var _ = System.Text.Encoding.GetEncoding("gb18030");
        }
        catch (ArgumentException)
        {
            return;
        }

        // Arrange: temp file (content irrelevant — explicit encoding overrides detection)
        var tempFile = Path.GetTempFileName();
        try
        {
            File.WriteAllText(tempFile, "test");

            // Act: request gb18030 explicitly
            var encoding = EncodingHelper.GetEncoding(tempFile, "gb18030");

            // Assert: must be GB18030 (CP 54936), not GB2312/GBK (CP 936).
            // Collapsing would silently truncate characters outside GBK's repertoire.
            Assert.Equal(54936, encoding.CodePage);
        }
        finally
        {
            if (File.Exists(tempFile))
                File.Delete(tempFile);
        }
    }

    [Fact]
    public void EncodingHelper_GetEncoding_Utf8NoBom_OverridesFileWithBom()
    {
        // Arrange: Create a file with UTF-8 BOM
        var tempFile = Path.GetTempFileName();
        try
        {
            var utf8WithBom = new UTF8Encoding(true);
            File.WriteAllText(tempFile, "test content", utf8WithBom);

            // Verify file has BOM
            var bytes = File.ReadAllBytes(tempFile);
            Assert.True(bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF,
                "Test file should have BOM");

            // Act: Get encoding with explicit utf8NoBOM
            var encoding = EncodingHelper.GetEncoding(tempFile, "utf8NoBOM");

            // Assert: Should return UTF-8 without BOM (explicit spec overrides file)
            Assert.IsType<UTF8Encoding>(encoding);
            Assert.Empty(encoding.GetPreamble());
        }
        finally
        {
            if (File.Exists(tempFile))
                File.Delete(tempFile);
        }
    }
}
