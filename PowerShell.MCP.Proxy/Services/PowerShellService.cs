using PowerShell.MCP.Proxy.Models;
using System.Text.Json;

namespace PowerShell.MCP.Proxy.Services;

public class PowerShellService : IPowerShellService
{
    private const string ResponseSeparator = "\n\n";

    private readonly NamedPipeClient _namedPipeClient;

    public PowerShellService(NamedPipeClient namedPipeClient)
    {
        _namedPipeClient = namedPipeClient;
    }

    public async Task<string> GetCurrentLocationFromPipeAsync(string pipeName, CancellationToken cancellationToken = default)
    {
        var requestParams = new GetCurrentLocationParams();
        var jsonRequest = JsonSerializer.Serialize(requestParams, PowerShellJsonRpcContext.Default.GetCurrentLocationParams);

        var response = await _namedPipeClient.SendRequestToAsync(pipeName, jsonRequest);

        if (string.IsNullOrEmpty(response))
        {
            throw new InvalidOperationException($"PowerShell.MCP module communication to console {ConsoleSessionManager.Instance.GetConsoleDisplayName(pipeName)} failed - no response received");
        }

        return ExtractResponseBody(response);
    }

    public async Task<GetStatusResponse?> GetStatusFromPipeAsync(string pipeName, CancellationToken cancellationToken = default)
    {
        var requestParams = new GetStatusParams();
        var jsonRequest = JsonSerializer.Serialize(requestParams, PowerShellJsonRpcContext.Default.GetStatusParams);

        var response = await _namedPipeClient.SendRequestToAsync(pipeName, jsonRequest);

        if (string.IsNullOrEmpty(response))
        {
            return null;
        }

        try
        {
            var jsonHeader = ExtractResponseHeader(response);
            return JsonSerializer.Deserialize(jsonHeader, GetStatusResponseContext.Default.GetStatusResponse);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[WARN] Failed to parse status response: {ex.Message}");
            return null;
        }
    }

    public async Task<string> ConsumeOutputFromPipeAsync(string pipeName, CancellationToken cancellationToken = default)
    {
        var requestParams = new ConsumeOutputParams();
        var jsonRequest = JsonSerializer.Serialize(requestParams, PowerShellJsonRpcContext.Default.ConsumeOutputParams);

        var response = await _namedPipeClient.SendRequestToAsync(pipeName, jsonRequest);

        return ExtractResponseBody(response);
    }

    public async Task<string?> ReadRunningOutputFromPipeAsync(string pipeName, CancellationToken cancellationToken = default)
    {
        var jsonRequest = JsonSerializer.Serialize(new RunningOutputParams(), PowerShellJsonRpcContext.Default.RunningOutputParams);
        var response = await _namedPipeClient.SendRequestToAsync(pipeName, jsonRequest);
        if (string.IsNullOrEmpty(response)) return null;
        try
        {
            using var header = JsonDocument.Parse(ExtractResponseHeader(response));
            if (!header.RootElement.TryGetProperty("running", out var running) || running.ValueKind != JsonValueKind.True)
                return null;
        }
        catch (JsonException)
        {
            return null;
        }
        var separatorIndex = response.IndexOf(ResponseSeparator);
        return separatorIndex >= 0 ? response[(separatorIndex + ResponseSeparator.Length)..] : "";
    }

    public async Task<bool> CacheOutputToPipeAsync(string pipeName, string output)
    {
        var requestParams = new CacheOutputParams { Output = output };
        var jsonRequest = JsonSerializer.Serialize(requestParams, PowerShellJsonRpcContext.Default.CacheOutputParams);

        var response = await _namedPipeClient.SendRequestToAsync(pipeName, jsonRequest);

        // SendRequestToAsync never throws: an unreachable console (the usual
        // cause here is a pipe name that went stale when the user closed the
        // console) comes back as an empty string. Without inspecting the
        // reply the caller cannot tell a preserved result from a lost one.
        return response.Contains("\"status\":\"success\"", StringComparison.Ordinal);
    }

    public async Task<string> ExecuteCommandToPipeAsync(string pipeName, string pipeline, Dictionary<string, string>? variables = null, int timeoutSeconds = 170, CancellationToken cancellationToken = default)
    {
        var requestParams = new ExecuteCommandParams
        {
            Pipeline = pipeline,
            TimeoutSeconds = timeoutSeconds,
            Variables = variables
        };

        var jsonRequest = JsonSerializer.Serialize(requestParams, PowerShellJsonRpcContext.Default.ExecuteCommandParams);

        var response = await _namedPipeClient.SendRequestToAsync(pipeName, jsonRequest);

        if (string.IsNullOrEmpty(response))
        {
            throw new InvalidOperationException($"PowerShell.MCP module communication to console {ConsoleSessionManager.Instance.GetConsoleDisplayName(pipeName)} failed for command: {pipeline}");
        }

        return response;
    }

    public async Task<ClaimConsoleResponse?> ClaimConsoleAsync(string pipeName, int proxyPid, string agentId, CancellationToken cancellationToken = default)
    {
        var requestParams = new ClaimConsoleParams { ProxyPid = proxyPid, AgentId = agentId };
        var jsonRequest = JsonSerializer.Serialize(requestParams, PowerShellJsonRpcContext.Default.ClaimConsoleParams);

        try
        {
            var response = await _namedPipeClient.SendRequestToAsync(pipeName, jsonRequest);

            if (string.IsNullOrEmpty(response))
            {
                return null;
            }

            return JsonSerializer.Deserialize(response, ClaimConsoleResponseContext.Default.ClaimConsoleResponse);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[WARN] ClaimConsoleAsync failed: {ex.Message}");
            return null;
        }
    }

    public async Task SetWindowTitleAsync(string pipeName, string title, CancellationToken cancellationToken = default)
    {
        var request = new SetWindowTitleParams { Title = title };
        var jsonRequest = JsonSerializer.Serialize(request, PowerShellJsonRpcContext.Default.SetWindowTitleParams);

        try
        {
            await _namedPipeClient.SendRequestToAsync(pipeName, jsonRequest);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[WARN] SetWindowTitleAsync failed: {ex.Message}");
        }
    }

    public async Task ExecuteSilentAsync(string pipeName, string pipeline, CancellationToken cancellationToken = default)
    {
        var request = new ExecuteSilentParams { Pipeline = pipeline };
        var jsonRequest = JsonSerializer.Serialize(request, PowerShellJsonRpcContext.Default.ExecuteSilentParams);

        try
        {
            await _namedPipeClient.SendRequestToAsync(pipeName, jsonRequest);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[WARN] ExecuteSilentAsync failed: {ex.Message}");
        }
    }

    public async Task<CommandAckResponse?> CancelAsync(string pipeName, CancellationToken cancellationToken = default)
    {
        var requestParams = new CancelParams();
        var jsonRequest = JsonSerializer.Serialize(requestParams, PowerShellJsonRpcContext.Default.CancelParams);

        var response = await _namedPipeClient.SendRequestToAsync(pipeName, jsonRequest);
        if (string.IsNullOrEmpty(response))
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize(ExtractResponseHeader(response), CommandAckResponseContext.Default.CommandAckResponse);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[WARN] CancelAsync parse failed: {ex.Message}");
            return null;
        }
    }

    /// <summary>
    /// Extracts the body part from a response (content after "\n\n" separator)
    /// </summary>
    private static string ExtractResponseBody(string response)
    {
        var separatorIndex = response.IndexOf(ResponseSeparator);
        return separatorIndex >= 0 ? response.Substring(separatorIndex + ResponseSeparator.Length) : response;
    }

    /// <summary>
    /// Extracts the header part from a response (content before "\n\n" separator)
    /// </summary>
    private static string ExtractResponseHeader(string response)
    {
        var separatorIndex = response.IndexOf(ResponseSeparator);
        return separatorIndex >= 0 ? response.Substring(0, separatorIndex) : response;
    }
}
