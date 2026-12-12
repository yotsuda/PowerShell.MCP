using Xunit;
using PowerShell.MCP.Cmdlets;
using System.Text;

namespace PowerShell.MCP.Tests;

public class TextFileUtilityTests
{
    [Fact]
    public void DetectEncoding_WithUtf8File_ReturnsUtf8()
    {
        // Arrange
        var tempFile = Path.GetTempFileName();
        var content = "This is a UTF-8 test file with 日本語";
        File.WriteAllText(tempFile, content, new UTF8Encoding(false));

        try
        {
            // Act
            var encoding = TextFileUtility.DetectEncoding(tempFile);

            // Assert
            Assert.NotNull(encoding);
            Assert.True(encoding is UTF8Encoding || encoding.CodePage == 65001);
        }
        finally
        {
            File.Delete(tempFile);
        }
    }

    [Fact]
    public void DetectFileMetadata_WithValidFile_ReturnsMetadata()
    {
        // Arrange
        var tempFile = Path.GetTempFileName();
        var lines = new[] { "Line 1", "Line 2", "Line 3" };
        File.WriteAllLines(tempFile, lines, new UTF8Encoding(false));

        try
        {
            // Act
            var metadata = TextFileUtility.DetectFileMetadata(tempFile);

            // Assert
            Assert.NotNull(metadata);
            Assert.NotNull(metadata.Encoding);
            Assert.NotNull(metadata.NewlineSequence);
        }
        finally
        {
            File.Delete(tempFile);
        }
    }

    [Fact]
    public void DetectFileMetadata_WithEmptyFile_ReturnsDefaultMetadata()
    {
        // Arrange
        var tempFile = Path.GetTempFileName();
        File.WriteAllText(tempFile, string.Empty);

        try
        {
            // Act
            var metadata = TextFileUtility.DetectFileMetadata(tempFile);

            // Assert
            Assert.NotNull(metadata);
            Assert.NotNull(metadata.Encoding);
            Assert.False(metadata.HasTrailingNewline);
        }
        finally
        {
            File.Delete(tempFile);
        }
    }

    [Theory]
    [InlineData(1, 3, 1, 3)]
    [InlineData(2, 2, 2, 2)]
    [InlineData(5, 10, 5, 10)]
    public void ParseLineRange_WithValidRange_ReturnsCorrectValues(int input1, int input2, int expectedStart, int expectedEnd)
    {
        // Arrange
        var lineRange = $"{input1},{input2}";

        // Act
        var (startLine, endLine) = TextFileUtility.ParseLineRange(lineRange);

        // Assert
        Assert.Equal(expectedStart, startLine);
        Assert.Equal(expectedEnd, endLine);
    }

    [Fact]
    public void ParseLineRange_WithNullRange_ReturnsZeroForBoth()
    {
        // Arrange
        string? lineRange = null;

        // Act
        var (startLine, endLine) = TextFileUtility.ParseLineRange(lineRange);

        // Assert
        Assert.Equal(1, startLine);
        Assert.Equal(int.MaxValue, endLine);
    }

    [Fact]
    public void ConvertToStringArray_WithString_ReturnsArray()
    {
        // Arrange
        var input = "test string";

        // Act
        var result = TextFileUtility.ConvertToStringArray(input);

        // Assert
        Assert.NotNull(result);
        Assert.Single(result);
        Assert.Equal("test string", result[0]);
    }

    [Fact]
    public void ConvertToStringArray_WithStringArray_ReturnsArray()
    {
        // Arrange
        var input = new[] { "line1", "line2" };

        // Act
        var result = TextFileUtility.ConvertToStringArray(input);

        // Assert
        Assert.NotNull(result);
        Assert.Equal(2, result.Length);
        Assert.Equal("line1", result[0]);
        Assert.Equal("line2", result[1]);
    }

    [Fact]
    public void ConvertToStringArray_WithNull_ReturnsEmptyArray()
    {
        // Arrange
        object? input = null;

        // Act
        var result = TextFileUtility.ConvertToStringArray(input);

        // Assert
        Assert.NotNull(result);
        Assert.Empty(result);
    }

    [Fact]
    public void GetRelativePath_WithValidPaths_ReturnsRelativePath()
    {
        // Arrange
        var fromPath = "C:\\Projects\\MyProject";
        var toPath = "C:\\Projects\\MyProject\\SubFolder\\file.txt";

        // Act
        var result = TextFileUtility.GetRelativePath(fromPath, toPath);

        // Assert
        Assert.NotNull(result);
        Assert.Contains("SubFolder", result);
    }

    [Fact]
    public void CreateBackup_WithValidFile_CreatesBackupFile()
    {
        // Arrange
        var tempFile = Path.GetTempFileName();
        File.WriteAllText(tempFile, "test content");

        try
        {
            // Act
            var backupPath = TextFileUtility.CreateBackup(tempFile);

            // Assert
            Assert.True(File.Exists(backupPath));
            Assert.Equal("test content", File.ReadAllText(backupPath));

            // Cleanup
            if (File.Exists(backupPath))
                File.Delete(backupPath);
        }
        finally
        {
            File.Delete(tempFile);
        }
    }

    [Fact]
    public void GetEncoding_WithUtf8Name_ReturnsUtf8Encoding()
    {
        // Arrange
        var tempFile = Path.GetTempFileName();
        File.WriteAllText(tempFile, "test");

        try
        {
            // Act
            var encoding = TextFileUtility.GetEncoding(tempFile, "utf-8");

            // Assert
            Assert.NotNull(encoding);
            Assert.True(encoding is UTF8Encoding || encoding.CodePage == 65001);
        }
        finally
        {
            File.Delete(tempFile);
        }
    }
    [Fact]
    public void DetectEncoding_WithShiftJISFile_ReturnsCorrectEncoding()
    {
        // Skip if Shift_JIS is not available (e.g., in .NET 9 without CodePages provider)
        try
        {
            var _ = System.Text.Encoding.GetEncoding("shift_jis");
        }
        catch (ArgumentException)
        {
            // Shift_JIS not available, skip test
            return;
        }

        // Arrange
        var tempFile = Path.GetTempFileName();
        var encoding = System.Text.Encoding.GetEncoding("shift_jis");
        var content = "これはShift_JISのテストです";
        File.WriteAllText(tempFile, content, encoding);

        try
        {
            // Act
            var detectedEncoding = TextFileUtility.DetectEncoding(tempFile);

            // Assert
            Assert.NotNull(detectedEncoding);
            // Shift_JIS might be detected or fall back to another encoding
            Assert.NotEqual(System.Text.Encoding.ASCII, detectedEncoding);
        }
        finally
        {
            File.Delete(tempFile);
        }
    }

    [Fact]
    public void GetEncoding_WithInvalidEncodingName_ReturnsDetectedEncoding()
    {
        // Arrange
        var tempFile = Path.GetTempFileName();
        File.WriteAllText(tempFile, "test content");

        try
        {
            // Act
            var encoding = TextFileUtility.GetEncoding(tempFile, "invalid-encoding-name");

            // Assert
            Assert.NotNull(encoding);
        }
        finally
        {
            File.Delete(tempFile);
        }
    }

    [Theory]
    [InlineData(1)]
    [InlineData(5)]
    [InlineData(100)]
    public void ParseLineRange_WithSingleElement_ReturnsSameForBoth(int value)
    {
        // Arrange
        var lineRange = $"{value}";

        // Act
        var (startLine, endLine) = TextFileUtility.ParseLineRange(lineRange);

        // Assert
        // Single value is treated as both start and end line
        Assert.Equal(value, startLine);
        Assert.Equal(value, endLine);
    }

    [Fact]
    public void DetectFileMetadata_WithWindowsLineEndings_DetectsCRLF()
    {
        // Arrange
        var tempFile = Path.GetTempFileName();
        File.WriteAllText(tempFile, "Line1\r\nLine2\r\n");

        try
        {
            // Act
            var metadata = TextFileUtility.DetectFileMetadata(tempFile);

            // Assert
            Assert.NotNull(metadata);
            Assert.Equal("\r\n", metadata.NewlineSequence);
            Assert.True(metadata.HasTrailingNewline);
        }
        finally
        {
            File.Delete(tempFile);
        }
    }

    [Fact]
    public void DetectFileMetadata_WithUnixLineEndings_DetectsLF()
    {
        // Arrange
        var tempFile = Path.GetTempFileName();
        File.WriteAllText(tempFile, "Line1\nLine2\n");

        try
        {
            // Act
            var metadata = TextFileUtility.DetectFileMetadata(tempFile);

            // Assert
            Assert.NotNull(metadata);
            Assert.Equal("\n", metadata.NewlineSequence);
            Assert.True(metadata.HasTrailingNewline);
        }
        finally
        {
            File.Delete(tempFile);
        }
    }

    [Fact]
    public void DetectFileMetadata_WithoutTrailingNewline_HasTrailingNewlineIsFalse()
    {
        // Arrange
        var tempFile = Path.GetTempFileName();
        File.WriteAllText(tempFile, "Line1\nLine2");

        try
        {
            // Act
            var metadata = TextFileUtility.DetectFileMetadata(tempFile);

            // Assert
            Assert.NotNull(metadata);
            Assert.False(metadata.HasTrailingNewline);
        }
        finally
        {
            File.Delete(tempFile);
        }
    }



    [Fact]
    public void CreateBackup_CreatesFileWithBakExtension()
    {
        // Arrange
        var tempFile = Path.GetTempFileName();
        File.WriteAllText(tempFile, "original content");

        try
        {
            // Act
            var backupPath = TextFileUtility.CreateBackup(tempFile);

            // Assert
            Assert.True(File.Exists(backupPath));
            Assert.EndsWith(".bak", backupPath);
            Assert.Equal("original content", File.ReadAllText(backupPath));

            // Cleanup
            if (File.Exists(backupPath))
                File.Delete(backupPath);
        }
        finally
        {
            File.Delete(tempFile);
        }
    }

    // ======================================================================
    // ProcessFileStreaming Tests
    // ======================================================================

    [Fact]
    public void ProcessFileStreaming_WithNormalFile_ProcessesAllLines()
    {
        // Arrange
        var inputFile = Path.GetTempFileName();
        var outputFile = Path.GetTempFileName();
        var lines = new[] { "Line 1", "Line 2", "Line 3" };
        File.WriteAllLines(inputFile, lines, new UTF8Encoding(false));

        var metadata = TextFileUtility.DetectFileMetadata(inputFile);
        var processedLines = new List<string>();

        try
        {
            // Act
            TextFileUtility.ProcessFileStreaming(
                inputFile,
                outputFile,
                metadata,
                (line, lineNum) => {
                    processedLines.Add(line);
                    return line.ToUpper();
                });

            // Assert
            Assert.Equal(3, processedLines.Count);
            var result = File.ReadAllLines(outputFile);
            Assert.Equal(3, result.Length);
            Assert.Equal("LINE 1", result[0]);
            Assert.Equal("LINE 2", result[1]);
            Assert.Equal("LINE 3", result[2]);
        }
        finally
        {
            File.Delete(inputFile);
            File.Delete(outputFile);
        }
    }

    [Fact]
    public void ProcessFileStreaming_WithEmptyFile_HandlesGracefully()
    {
        // Arrange
        var inputFile = Path.GetTempFileName();
        var outputFile = Path.GetTempFileName();
        File.WriteAllText(inputFile, string.Empty);

        var metadata = TextFileUtility.DetectFileMetadata(inputFile);

        try
        {
            // Act
            TextFileUtility.ProcessFileStreaming(
                inputFile,
                outputFile,
                metadata,
                (line, lineNum) => line.ToUpper());

            // Assert
            var result = File.ReadAllText(outputFile);
            Assert.Empty(result);
        }
        finally
        {
            File.Delete(inputFile);
            File.Delete(outputFile);
        }
    }

    [Fact]
    public void ProcessFileStreaming_PreservesTrailingNewline()
    {
        // Arrange
        var inputFile = Path.GetTempFileName();
        var outputFile = Path.GetTempFileName();
        File.WriteAllText(inputFile, "Line 1\nLine 2\n", new UTF8Encoding(false));

        var metadata = TextFileUtility.DetectFileMetadata(inputFile);

        try
        {
            // Act
            TextFileUtility.ProcessFileStreaming(
                inputFile,
                outputFile,
                metadata,
                (line, lineNum) => line);

            // Assert
            var result = File.ReadAllText(outputFile);
            Assert.EndsWith("\n", result);
        }
        finally
        {
            File.Delete(inputFile);
            File.Delete(outputFile);
        }
    }

    [Fact]
    public void ProcessFileStreaming_WithoutTrailingNewline_DoesNotAddOne()
    {
        // Arrange
        var inputFile = Path.GetTempFileName();
        var outputFile = Path.GetTempFileName();
        File.WriteAllText(inputFile, "Line 1\nLine 2", new UTF8Encoding(false));

        var metadata = TextFileUtility.DetectFileMetadata(inputFile);

        try
        {
            // Act
            TextFileUtility.ProcessFileStreaming(
                inputFile,
                outputFile,
                metadata,
                (line, lineNum) => line);

            // Assert
            var result = File.ReadAllText(outputFile);
            Assert.DoesNotMatch(@"\n$", result);
        }
        finally
        {
            File.Delete(inputFile);
            File.Delete(outputFile);
        }
    }

    [Fact]
    public void ProcessFileStreaming_PreservesEncoding()
    {
        // Arrange
        var inputFile = Path.GetTempFileName();
        var outputFile = Path.GetTempFileName();
        var content = "日本語テスト";
        File.WriteAllText(inputFile, content, new UTF8Encoding(false));

        var metadata = TextFileUtility.DetectFileMetadata(inputFile);

        try
        {
            // Act
            TextFileUtility.ProcessFileStreaming(
                inputFile,
                outputFile,
                metadata,
                (line, lineNum) => line);

            // Assert
            var result = File.ReadAllText(outputFile, new UTF8Encoding(false));
            Assert.Equal(content, result);
        }
        finally
        {
            File.Delete(inputFile);
            File.Delete(outputFile);
        }
    }

    [Fact]
    public void ProcessFileStreaming_PreservesWindowsLineEndings()
    {
        // Arrange
        var inputFile = Path.GetTempFileName();
        var outputFile = Path.GetTempFileName();
        File.WriteAllText(inputFile, "Line 1\r\nLine 2\r\nLine 3\r\n", new UTF8Encoding(false));

        var metadata = TextFileUtility.DetectFileMetadata(inputFile);

        try
        {
            // Act
            TextFileUtility.ProcessFileStreaming(
                inputFile,
                outputFile,
                metadata,
                (line, lineNum) => line);

            // Assert
            var result = File.ReadAllText(outputFile);
            Assert.Contains("\r\n", result);
            Assert.DoesNotContain("\n\n", result); // Should not have double newlines
        }
        finally
        {
            File.Delete(inputFile);
            File.Delete(outputFile);
        }
    }

    // ======================================================================
    // ReplaceFileAtomic Tests
    // ======================================================================

    [Fact]
    public void ReplaceFileAtomic_WithNewFile_CreatesFile()
    {
        // Arrange
        var targetFile = Path.Combine(Path.GetTempPath(), "test_new_" + Guid.NewGuid() + ".txt");
        var tempFile = Path.GetTempFileName();
        File.WriteAllText(tempFile, "new content");

        try
        {
            // Act
            TextFileUtility.ReplaceFileAtomic(targetFile, tempFile);

            // Assert
            Assert.True(File.Exists(targetFile));
            Assert.Equal("new content", File.ReadAllText(targetFile));
            Assert.False(File.Exists(tempFile)); // Temp file should be moved
        }
        finally
        {
            if (File.Exists(targetFile))
                File.Delete(targetFile);
            if (File.Exists(tempFile))
                File.Delete(tempFile);
        }
    }

    [Fact]
    public void ReplaceFileAtomic_WithExistingFile_ReplacesAtomically()
    {
        // Arrange
        var targetFile = Path.GetTempFileName();
        var tempFile = Path.GetTempFileName();
        File.WriteAllText(targetFile, "original content");
        File.WriteAllText(tempFile, "new content");

        try
        {
            // Act
            TextFileUtility.ReplaceFileAtomic(targetFile, tempFile);

            // Assert
            Assert.True(File.Exists(targetFile));
            Assert.Equal("new content", File.ReadAllText(targetFile));
            Assert.False(File.Exists(tempFile)); // Temp file should be moved
        }
        finally
        {
            if (File.Exists(targetFile))
                File.Delete(targetFile);
            if (File.Exists(tempFile))
                File.Delete(tempFile);
        }
    }

    [Fact]
    public void ReplaceFileAtomic_RemovesTemporaryBackupFile()
    {
        // Arrange
        var targetFile = Path.GetTempFileName();
        var tempFile = Path.GetTempFileName();
        File.WriteAllText(targetFile, "original");
        File.WriteAllText(tempFile, "new");

        var dir = Path.GetDirectoryName(Path.GetFullPath(targetFile))!;
        var backupPattern = $".{Path.GetFileName(targetFile)}.*.bak";

        try
        {
            // Act
            TextFileUtility.ReplaceFileAtomic(targetFile, tempFile);

            // Assert
            Assert.Empty(Directory.GetFiles(dir, backupPattern)); // scratch backup is deleted
            Assert.False(File.Exists(targetFile + ".tmp"));       // and no longer uses a fixed name
            Assert.Equal("new", File.ReadAllText(targetFile));
        }
        finally
        {
            if (File.Exists(targetFile))
                File.Delete(targetFile);
            if (File.Exists(tempFile))
                File.Delete(tempFile);
            foreach (var leftover in Directory.GetFiles(dir, backupPattern))
                File.Delete(leftover);
        }
    }

    [Fact]
    public void ReplaceFileAtomic_WhenTargetIsLocked_ReportsPathsAndLeavesFileIntact()
    {
        // File.Replace's lock semantics (ERROR_UNABLE_TO_MOVE_REPLACEMENT) are Windows-specific;
        // on Unix the rename succeeds regardless of open handles, so there is nothing to assert.
        if (!OperatingSystem.IsWindows())
            return;

        // Arrange — a holder that denies sharing stands in for the antivirus scan / indexer /
        // editor that made #55 fail after the preview was already printed.
        var targetFile = Path.GetTempFileName();
        var tempFile = Path.GetTempFileName();
        File.WriteAllText(targetFile, "original");
        File.WriteAllText(tempFile, "new");

        var dir = Path.GetDirectoryName(Path.GetFullPath(targetFile))!;
        var backupPattern = $".{Path.GetFileName(targetFile)}.*.bak";

        try
        {
            IOException ex;
            using (new FileStream(targetFile, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                // Act
                ex = Assert.Throws<IOException>(() => TextFileUtility.ReplaceFileAtomic(targetFile, tempFile));
            }

            // Assert — the error must name the paths, not just the bare .NET sentence.
            Assert.Contains(targetFile, ex.Message);
            Assert.Contains(tempFile, ex.Message);
            Assert.Contains("Win32 error", ex.Message);
            Assert.NotNull(ex.InnerException);

            // The target keeps its original content, and nothing is left behind to make the
            // next edit of this file fail the same way.
            Assert.Equal("original", File.ReadAllText(targetFile));
            Assert.Empty(Directory.GetFiles(dir, backupPattern));
        }
        finally
        {
            if (File.Exists(targetFile))
                File.Delete(targetFile);
            if (File.Exists(tempFile))
                File.Delete(tempFile);
            foreach (var leftover in Directory.GetFiles(dir, backupPattern))
                File.Delete(leftover);
        }
    }

    [Fact]
    public void ReplaceFileAtomic_OnUnix_KeepsTheFileMode()
    {
        // rename(2) would leave the target with the temp file's mode; an edited script
        // must stay executable. Windows keeps attributes in File.Replace itself.
        if (OperatingSystem.IsWindows())
            return;

        var targetFile = Path.GetTempFileName();
        var tempFile = Path.GetTempFileName();
        File.WriteAllText(targetFile, "#!/bin/sh\necho original\n");
        File.WriteAllText(tempFile, "#!/bin/sh\necho new\n");
        var mode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute |
                   UnixFileMode.GroupRead | UnixFileMode.GroupExecute;
        File.SetUnixFileMode(targetFile, mode);

        try
        {
            TextFileUtility.ReplaceFileAtomic(targetFile, tempFile);

            Assert.Equal("#!/bin/sh\necho new\n", File.ReadAllText(targetFile));
            Assert.Equal(mode, File.GetUnixFileMode(targetFile));
        }
        finally
        {
            if (File.Exists(targetFile))
                File.Delete(targetFile);
            if (File.Exists(tempFile))
                File.Delete(tempFile);
        }
    }

    [Fact]
    public void ReplaceFileAtomic_OnUnix_RefusesAReadOnlyFile()
    {
        // rename(2) only needs the directory writable, so without a check a file its
        // owner made read-only would be replaced. Windows refuses it in File.Replace.
        if (OperatingSystem.IsWindows())
            return;

        var targetFile = Path.GetTempFileName();
        var tempFile = Path.GetTempFileName();
        File.WriteAllText(targetFile, "original");
        File.WriteAllText(tempFile, "new");
        File.SetUnixFileMode(targetFile, UnixFileMode.UserRead | UnixFileMode.GroupRead);

        try
        {
            Assert.Throws<UnauthorizedAccessException>(() => TextFileUtility.ReplaceFileAtomic(targetFile, tempFile));
            Assert.Equal("original", File.ReadAllText(targetFile));
        }
        finally
        {
            File.SetUnixFileMode(targetFile, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            File.Delete(targetFile);
            if (File.Exists(tempFile))
                File.Delete(tempFile);
        }
    }

    // ======================================================================
    // TryUpgradeEncodingIfNeeded Tests
    // ======================================================================

    [Fact]
    public void TryUpgradeEncodingIfNeeded_WithNonAsciiContent_UpgradesToUtf8()
    {
        // Arrange
        var metadata = new TextFileUtility.FileMetadata
        {
            Encoding = Encoding.ASCII,
            NewlineSequence = "\n",
            HasTrailingNewline = true
        };
        var contentLines = new[] { "Hello", "日本語", "World" };

        // Act
        var upgraded = TextFileUtility.TryUpgradeEncodingIfNeeded(
            metadata,
            contentLines,
            encodingExplicitlySpecified: false,
            out var message);

        // Assert
        Assert.True(upgraded);
        Assert.NotNull(message);
        Assert.Contains("UTF-8", message);
        Assert.IsType<UTF8Encoding>(metadata.Encoding);
    }

    [Fact]
    public void TryUpgradeEncodingIfNeeded_WithAsciiContent_DoesNotUpgrade()
    {
        // Arrange
        var metadata = new TextFileUtility.FileMetadata
        {
            Encoding = Encoding.ASCII,
            NewlineSequence = "\n",
            HasTrailingNewline = true
        };
        var contentLines = new[] { "Hello", "World", "ASCII only" };

        // Act
        var upgraded = TextFileUtility.TryUpgradeEncodingIfNeeded(
            metadata,
            contentLines,
            encodingExplicitlySpecified: false,
            out var message);

        // Assert
        Assert.False(upgraded);
        Assert.Null(message);
        Assert.Equal(Encoding.ASCII, metadata.Encoding);
    }

    [Fact]
    public void TryUpgradeEncodingIfNeeded_WithExplicitEncoding_DoesNotUpgrade()
    {
        // Arrange
        var metadata = new TextFileUtility.FileMetadata
        {
            Encoding = Encoding.ASCII,
            NewlineSequence = "\n",
            HasTrailingNewline = true
        };
        var contentLines = new[] { "Hello", "日本語", "World" };

        // Act
        var upgraded = TextFileUtility.TryUpgradeEncodingIfNeeded(
            metadata,
            contentLines,
            encodingExplicitlySpecified: true, // Explicitly specified
            out var message);

        // Assert
        Assert.False(upgraded);
        Assert.Null(message);
        Assert.Equal(Encoding.ASCII, metadata.Encoding);
    }

    [Fact]
    public void TryUpgradeEncodingIfNeeded_WithUtf8Encoding_DoesNotUpgrade()
    {
        // Arrange
        var metadata = new TextFileUtility.FileMetadata
        {
            Encoding = new UTF8Encoding(false),
            NewlineSequence = "\n",
            HasTrailingNewline = true
        };
        var contentLines = new[] { "Hello", "日本語", "World" };

        // Act
        var upgraded = TextFileUtility.TryUpgradeEncodingIfNeeded(
            metadata,
            contentLines,
            encodingExplicitlySpecified: false,
            out var message);

        // Assert
        Assert.False(upgraded);
        Assert.Null(message);
    }

    [Fact]
    public void TryUpgradeEncodingIfNeeded_WithEmptyContent_DoesNotUpgrade()
    {
        // Arrange
        var metadata = new TextFileUtility.FileMetadata
        {
            Encoding = Encoding.ASCII,
            NewlineSequence = "\n",
            HasTrailingNewline = false
        };
        var contentLines = Array.Empty<string>();

        // Act
        var upgraded = TextFileUtility.TryUpgradeEncodingIfNeeded(
            metadata,
            contentLines,
            encodingExplicitlySpecified: false,
            out var message);

        // Assert
        Assert.False(upgraded);
        Assert.Null(message);
    }

    // ======================================================================
    // ParseLineRange Tests - Zero and Negative Values (End of File)
    // ======================================================================

    [Theory]
    [InlineData(100, -1, 100, int.MaxValue)]  // -1 means end of file
    [InlineData(100, 0, 100, int.MaxValue)]   // 0 means end of file
    [InlineData(50, -99, 50, int.MaxValue)]   // Any negative value means end of file
    [InlineData(1, -1, 1, int.MaxValue)]      // From first line to end
    public void ParseLineRange_WithZeroOrNegativeEnd_ReturnsMaxValue(int start, int end, int expectedStart, int expectedEnd)
    {
        // Arrange
        var lineRange = $"{start},{end}";

        // Act
        var (startLine, endLine) = TextFileUtility.ParseLineRange(lineRange);

        // Assert
        Assert.Equal(expectedStart, startLine);
        Assert.Equal(expectedEnd, endLine);
    }

    [Fact]
    public void ParseLineRange_WithSingleValue_ReturnsSameStartAndEnd()
    {
        // Arrange
        var lineRange = "100";

        // Act
        var (startLine, endLine) = TextFileUtility.ParseLineRange(lineRange);

        // Assert
        Assert.Equal(100, startLine);
        Assert.Equal(100, endLine);  // Single value = that line only
    }

    [Theory]
    [InlineData(1, 10)]
    [InlineData(50, 100)]
    [InlineData(200, 300)]
    public void ParseLineRange_WithPositiveRange_ReturnsExactRange(int start, int end)
    {
        // Arrange
        var lineRange = $"{start},{end}";

        // Act
        var (startLine, endLine) = TextFileUtility.ParseLineRange(lineRange);

        // Assert
        Assert.Equal(start, startLine);
        Assert.Equal(end, endLine);
    }

    [Fact]
    public void ParseLineRange_WithMoreThanTwoValues_ThrowsArgumentException()
    {
        // Arrange
        var lineRange = "1,2,3";

        // Act & Assert
        var exception = Assert.Throws<ArgumentException>(() =>
            TextFileUtility.ParseLineRange(lineRange));
        Assert.Contains("LineRange accepts 1 or 2 values", exception.Message);
    }

    // ======================================================================
    // ParseLineRange Tests - Dash Format
    // ======================================================================

    [Theory]
    [InlineData("10-20", 10, 20)]
    [InlineData("1-100", 1, 100)]
    [InlineData("50-50", 50, 50)]
    public void ParseLineRange_DashFormat_ReturnsCorrectRange(string input, int expectedStart, int expectedEnd)
    {
        var (startLine, endLine) = TextFileUtility.ParseLineRange(input);
        Assert.Equal(expectedStart, startLine);
        Assert.Equal(expectedEnd, endLine);
    }

    [Fact]
    public void ParseLineRange_DashFormat_NegativeStart()
    {
        // "-10-20" → start=-10, end=20
        var (startLine, endLine) = TextFileUtility.ParseLineRange("-10-20");
        Assert.Equal(-10, startLine);
        Assert.Equal(20, endLine);
    }

    [Fact]
    public void ParseLineRange_DashFormat_NegativeEnd()
    {
        // "10--1" → start=10, end=-1 → end=MaxValue
        var (startLine, endLine) = TextFileUtility.ParseLineRange("10--1");
        Assert.Equal(10, startLine);
        Assert.Equal(int.MaxValue, endLine);
    }

    [Fact]
    public void ParseLineRange_DashFormat_MultipleDashes_ThrowsArgumentException()
    {
        var exception = Assert.Throws<ArgumentException>(() =>
            TextFileUtility.ParseLineRange("10-20-30"));
        Assert.Contains("LineRange accepts 1 or 2 values", exception.Message);
    }

    // ======================================================================
    // ParseLineRange Tests - String Array Overload (PowerShell parameter binding)
    // ======================================================================

    [Fact]
    public void ParseLineRange_StringArray_Null_ReturnsDefaults()
    {
        var (startLine, endLine) = TextFileUtility.ParseLineRange((string[]?)null);
        Assert.Equal(1, startLine);
        Assert.Equal(int.MaxValue, endLine);
    }

    [Fact]
    public void ParseLineRange_StringArray_Empty_ReturnsDefaults()
    {
        var (startLine, endLine) = TextFileUtility.ParseLineRange(Array.Empty<string>());
        Assert.Equal(1, startLine);
        Assert.Equal(int.MaxValue, endLine);
    }

    [Fact]
    public void ParseLineRange_StringArray_SingleElement_DashFormat()
    {
        // -LineRange '10-20' → string[] { "10-20" }
        var (startLine, endLine) = TextFileUtility.ParseLineRange(new[] { "10-20" });
        Assert.Equal(10, startLine);
        Assert.Equal(20, endLine);
    }

    [Fact]
    public void ParseLineRange_StringArray_TwoElements_CommaFromPowerShell()
    {
        // -LineRange 10,20 → string[] { "10", "20" } (PowerShell splits on comma)
        var (startLine, endLine) = TextFileUtility.ParseLineRange(new[] { "10", "20" });
        Assert.Equal(10, startLine);
        Assert.Equal(20, endLine);
    }

    [Fact]
    public void ParseLineRange_StringArray_SingleValue()
    {
        // -LineRange 5 → string[] { "5" }
        var (startLine, endLine) = TextFileUtility.ParseLineRange(new[] { "5" });
        Assert.Equal(5, startLine);
        Assert.Equal(5, endLine);
    }

    [Fact]
    public void ParseLineRange_StringArray_NegativeTail()
    {
        // -LineRange -10 → string[] { "-10" } (PowerShell treats as string, not subtraction)
        var (startLine, endLine) = TextFileUtility.ParseLineRange(new[] { "-10" });
        Assert.Equal(-10, startLine);
        Assert.Equal(-10, endLine);
    }

    [Fact]
    public void ParseLineRange_StringArray_ThreeElements_ThrowsArgumentException()
    {
        // -LineRange 1,2,3 → string[] { "1", "2", "3" } → joined as "1,2,3"
        var exception = Assert.Throws<ArgumentException>(() =>
            TextFileUtility.ParseLineRange(new[] { "1", "2", "3" }));
        Assert.Contains("LineRange accepts 1 or 2 values", exception.Message);
    }

    [Fact]
    public void ClipContextLine_ShortLine_Unchanged()
    {
        Assert.Equal("short", TextFileUtility.ClipContextLine("short", 10));
        Assert.Equal("exactly10!", TextFileUtility.ClipContextLine("exactly10!", 10));
    }

    [Fact]
    public void ClipContextLine_LongLine_ClipsAndCountsTheRest()
    {
        Assert.Equal("abcde… (+3 chars)", TextFileUtility.ClipContextLine("abcdefgh", 5));
    }

    [Fact]
    public void ClipContextLine_EscapeSequencesDoNotCount()
    {
        // 5 visible characters inside color codes: not clipped at 5
        var colored = "\x1b[33mabcde\x1b[0m";
        Assert.Equal(colored, TextFileUtility.ClipContextLine(colored, 5));
    }

    [Fact]
    public void ClipContextLine_CutInsideColor_ResetsBeforeMarker()
    {
        var clipped = TextFileUtility.ClipContextLine("ab\x1b[33mcdefgh\x1b[0m", 4);
        Assert.Equal("ab\x1b[33mcd\x1b[0m… (+4 chars)", clipped);
    }

    [Fact]
    public void ClipContextLine_NeverSplitsASurrogatePair()
    {
        // "😀" is one character made of two UTF-16 units
        var clipped = TextFileUtility.ClipContextLine("a😀b😀c", 2);
        Assert.Equal("a😀… (+3 chars)", clipped);
    }
}
