using System.Diagnostics;
using System.Globalization;

namespace PowerShell.MCP;

/// <summary>
/// Truncates large command output to preserve AI context window budget.
/// Saves the full output to a temp file so the AI can retrieve it via Read tool if needed.
/// </summary>
/// <remarks>
/// <para>Change log:</para>
/// <para>2026-11-16: Added a validated environment-variable override for the output
/// truncation threshold at the operator's request. This repository has no canonical
/// requirement or acceptance-criterion ID for the change.</para>
/// </remarks>
public static class OutputTruncationHelper
{
    internal const string TruncationThresholdEnvironmentVariable =
        "POWERSHELL_MCP_OUTPUT_TRUNCATION_THRESHOLD";
    internal const int DefaultTruncationThreshold = 15_000;
    internal const int PreviewHeadSize = 1000;
    internal const int PreviewTailSize = 2000;

    /// <summary>
    /// Gets the active character-count threshold from the process environment, falling
    /// back to <see cref="DefaultTruncationThreshold"/> when the override is absent or invalid.
    /// </summary>
    internal static int TruncationThreshold => ResolveTruncationThreshold(
        Environment.GetEnvironmentVariable(TruncationThresholdEnvironmentVariable));

    // Keep the default threshold above the combined preview sizes.
    private static readonly bool _ = Validate();
    private static bool Validate()
    {
        Debug.Assert(
            DefaultTruncationThreshold > PreviewHeadSize + PreviewTailSize,
            $"DefaultTruncationThreshold ({DefaultTruncationThreshold}) must be greater than " +
            $"PreviewHeadSize + PreviewTailSize ({PreviewHeadSize + PreviewTailSize}).");
        return true;
    }
    internal const string OutputDirectoryName = "PowerShell.MCP.Output";
    internal const int MaxFileAgeMinutes = 120;
    internal const int NewlineScanLimit = 200;

    /// <summary>
    /// Resolves an optional character-count override for the truncation threshold.
    /// </summary>
    /// <param name="value">The environment-variable value to validate.</param>
    /// <returns>
    /// The configured threshold when it is an invariant integer larger than the combined
    /// preview sizes; otherwise, <see cref="DefaultTruncationThreshold"/>.
    /// </returns>
    internal static int ResolveTruncationThreshold(string? value)
    {
        return int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var threshold)
            && threshold > PreviewHeadSize + PreviewTailSize
                ? threshold
                : DefaultTruncationThreshold;
    }

    /// <summary>
    /// Returns the output unchanged if within threshold, otherwise saves the full content
    /// to a temp file and returns a head+tail preview with the file path.
    /// </summary>
    /// <param name="remote">The console runs under remote control: the file is saved on THIS machine,
    /// which is the remote one for the AI, so point it at execute_remote_command, not execute_command
    /// (which would look for the path on the AI's own machine).</param>
    public static string TruncateIfNeeded(string output, string? outputDirectory = null, bool remote = false)
    {
        if (output.Length <= TruncationThreshold)
            return output;

        // Keep the pipeline's status line at the very top, ahead of the
        // "Output too large" notice, so the response still opens with the
        // outcome (success / errors / console / location) like any other.
        var (statusLine, body) = SplitStatusLine(output);

        // The body can be shorter than the combined preview sizes after removing the status line.
        var headEnd = FindHeadBoundary(body, PreviewHeadSize);
        var tailStart = Math.Max(headEnd, FindTailBoundary(body, PreviewTailSize));
        var head = body[..headEnd];
        var tail = body[tailStart..];

        var omitted = tailStart - headEnd;

        var filePath = SaveOutputToFile(output, outputDirectory);

        var sb = new System.Text.StringBuilder();

        if (statusLine != null)
        {
            sb.AppendLine(statusLine);
            sb.AppendLine();
        }

        if (filePath != null)
        {
            var where = remote ? " on the remote machine" : "";
            var tool = remote ? "execute_remote_command" : "execute_command";
            sb.AppendLine($"Output too large ({output.Length} characters). Full output saved{where} to: {filePath}");
            sb.AppendLine($"Use {tool}('Show-TextFiles \"{filePath}\" -Contains \"search term\"') or -Pattern \"regex\" to search the output.");
        }
        else
        {
            // Disk save failed — still provide the preview without a file path
            sb.AppendLine($"Output too large ({output.Length} characters). Could not save full output to file.");
        }

        sb.AppendLine();
        sb.AppendLine("--- Preview (first ~1000 chars) ---");
        sb.AppendLine(head);
        sb.AppendLine($"--- truncated ({omitted} chars omitted) ---");
        sb.AppendLine("--- Preview (last ~2000 chars) ---");
        sb.Append(tail);

        return sb.ToString();
    }

    /// <summary>
    /// Splits off a leading pipeline status line ("✓ / ✗ / ⚠ Pipeline ... | ...").
    /// Returns (null, output) when the output doesn't start with one.
    /// </summary>
    internal static (string? StatusLine, string Body) SplitStatusLine(string output)
    {
        var newline = output.IndexOf('\n');
        var firstLine = (newline >= 0 ? output[..newline] : output).TrimEnd('\r');
        var isStatusLine = firstLine.Length > 2
            && "✓✗⚠".Contains(firstLine[0])
            && firstLine[1] == ' '
            && firstLine.Contains(" | ");
        if (!isStatusLine)
            return (null, output);
        var body = newline >= 0 ? output[(newline + 1)..].TrimStart('\r', '\n') : "";
        return (firstLine, body);
    }

    /// <summary>
    /// Saves the full output to a timestamped temp file and triggers opportunistic cleanup.
    /// Returns the file path on success, null on failure.
    /// </summary>
    internal static string? SaveOutputToFile(string output, string? outputDirectory = null)
    {
        try
        {
            var directory = outputDirectory
                ?? Path.Combine(Path.GetTempPath(), OutputDirectoryName);

            Directory.CreateDirectory(directory);

            var timestamp = DateTime.Now.ToString("yyyyMMdd_HHmmss_fff");
            var random = Path.GetRandomFileName();
            var fileName = $"pwsh_output_{timestamp}_{random}.txt";
            var filePath = Path.Combine(directory, fileName);

            File.WriteAllText(filePath, output);

            // Opportunistic cleanup — never let it block or fail the save
            CleanupOldOutputFiles(directory);

            return filePath;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Deletes pwsh_output_*.txt files older than <see cref="MaxFileAgeMinutes"/> minutes.
    /// Each deletion is individually guarded so a locked file does not prevent other cleanups.
    /// </summary>
    internal static void CleanupOldOutputFiles(string? directory = null)
    {
        try
        {
            var dir = directory
                ?? Path.Combine(Path.GetTempPath(), OutputDirectoryName);

            if (!Directory.Exists(dir))
                return;

            var cutoff = DateTime.Now.AddMinutes(-MaxFileAgeMinutes);

            foreach (var file in Directory.EnumerateFiles(dir, "pwsh_output_*.txt"))
            {
                try
                {
                    if (File.GetLastWriteTime(file) < cutoff)
                        File.Delete(file);
                }
                catch (IOException)
                {
                    // Another thread may be writing — safe to ignore
                }
            }
        }
        catch
        {
            // Directory enumeration itself failed — nothing to clean up
        }
    }

    /// <summary>
    /// Finds a head cut position aligned to the nearest preceding newline within scan limit.
    /// </summary>
    private static int FindHeadBoundary(string output, int nominalSize)
    {
        if (nominalSize >= output.Length)
            return output.Length;

        // Search backward from nominalSize for a newline, up to NewlineScanLimit chars
        var searchStart = Math.Max(0, nominalSize - NewlineScanLimit);
        var lastNewline = output.LastIndexOf('\n', nominalSize - 1, nominalSize - searchStart);

        // Cut after the newline to keep complete lines in the head
        return lastNewline >= 0 ? lastNewline + 1 : nominalSize;
    }

    /// <summary>
    /// Finds a tail start position aligned to the nearest following newline within scan limit.
    /// </summary>
    private static int FindTailBoundary(string output, int nominalSize)
    {
        var nominalStart = output.Length - nominalSize;
        if (nominalStart <= 0)
            return 0;

        // Search forward from nominalStart for a newline, up to NewlineScanLimit chars
        var searchEnd = Math.Min(output.Length, nominalStart + NewlineScanLimit);
        var nextNewline = output.IndexOf('\n', nominalStart, searchEnd - nominalStart);

        // Start at the character after the newline to begin on a fresh line
        return nextNewline >= 0 ? nextNewline + 1 : nominalStart;
    }
}
