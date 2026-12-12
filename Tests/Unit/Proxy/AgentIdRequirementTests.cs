using PowerShell.MCP.Proxy.Services;
using PowerShell.MCP.Proxy.Tools;
using Xunit;

namespace PowerShell.MCP.Tests.Unit.Proxy;

/// <summary>
/// --require-agent-id refuses the shared "default" agent. These tests pass the
/// flag as an argument instead of setting the static one, which other tests in
/// the same run would otherwise see.
/// </summary>
public class AgentIdRequirementTests
{
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("default")]
    public void ResolveAgentId_Required_RefusesTheDefaultAgent(string? agentId)
    {
        var (id, allocated, error) = PowerShellTools.ResolveAgentId(false, agentId, requireAgentId: true);

        Assert.Equal(PowerShellTools.AgentIdRequiredError, error);
        Assert.False(allocated);
        Assert.Equal("default", id);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("default")]
    public void ResolveAgentId_NotRequired_KeepsTheDefaultAgent(string? agentId)
    {
        var (id, allocated, error) = PowerShellTools.ResolveAgentId(false, agentId, requireAgentId: false);

        Assert.Null(error);
        Assert.False(allocated);
        Assert.Equal("default", id);
    }

    [Fact]
    public void ResolveAgentId_Required_AllocatesOnIsSubagent()
    {
        var (id, allocated, error) = PowerShellTools.ResolveAgentId(true, null, requireAgentId: true);

        Assert.Null(error);
        Assert.True(allocated);
        Assert.True(ConsoleSessionManager.Instance.IsValidAgentId(id));
        // A conversation's id, so its console keeps its last console when idle.
        Assert.StartsWith(ConsoleSessionManager.ConversationIdPrefix, id);
    }

    [Fact]
    public void ResolveAgentId_NotRequired_AllocatesASubAgentId()
    {
        var (id, allocated, _) = PowerShellTools.ResolveAgentId(true, null, requireAgentId: false);

        Assert.True(allocated);
        Assert.StartsWith("sa-", id);
    }

    [Fact]
    public void ConversationIdPrefix_IsTheOneTheConsoleReads()
    {
        // The proxy writes it, the module's ConsoleLiveness reads it.
        Assert.Equal(PowerShell.MCP.Services.ConsoleLiveness.ConversationIdPrefix, ConsoleSessionManager.ConversationIdPrefix);
    }

    [Fact]
    public void ResolveAgentId_Required_AcceptsAnAllocatedId()
    {
        var allocatedId = ConsoleSessionManager.Instance.AllocateSubAgentId();

        var (id, allocated, error) = PowerShellTools.ResolveAgentId(false, allocatedId, requireAgentId: true);

        Assert.Null(error);
        Assert.False(allocated);
        Assert.Equal(allocatedId, id);
    }

    [Fact]
    public void ResolveAgentId_Required_UnknownIdError_DoesNotSpeakOfSubAgentsOnly()
    {
        var (_, _, error) = PowerShellTools.ResolveAgentId(false, "sa-00000000", requireAgentId: true);

        Assert.NotNull(error);
        Assert.Contains("Invalid agent_id 'sa-00000000'", error);
        Assert.Contains("start_console with is_subagent=true", error);
        Assert.DoesNotContain("Sub-agents", error);
    }

    [Fact]
    public void ResolveAgentId_NotRequired_UnknownIdError_IsUnchanged()
    {
        var (_, _, error) = PowerShellTools.ResolveAgentId(false, "sa-00000000", requireAgentId: false);

        Assert.NotNull(error);
        Assert.Contains("Sub-agents must first call start_console", error);
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData("", false)]
    [InlineData("default", false)]
    [InlineData(null, true)]
    public void ValidateWaitAgentId_Required_RefusesTheDefaultAgent(string? agentId, bool isSubAgent)
    {
        var (_, error) = PowerShellTools.ValidateWaitAgentId(agentId, isSubAgent, requireAgentId: true);

        Assert.NotNull(error);
        Assert.DoesNotContain("Sub-agents", error);
    }

    [Fact]
    public void ValidateWaitAgentId_NotRequired_KeepsTheDefaultAgent()
    {
        var (id, error) = PowerShellTools.ValidateWaitAgentId(null, false, requireAgentId: false);

        Assert.Null(error);
        Assert.Equal("default", id);
    }

    [Fact]
    public void ValidateWaitAgentId_NotRequired_SubAgentWithoutId_IsRefusedAsBefore()
    {
        var (_, error) = PowerShellTools.ValidateWaitAgentId(null, true, requireAgentId: false);

        Assert.NotNull(error);
        Assert.Contains("Sub-agents must obtain an agent_id", error);
    }

    [Fact]
    public void ValidateWaitAgentId_Required_AcceptsAnAllocatedId()
    {
        var allocatedId = ConsoleSessionManager.Instance.AllocateSubAgentId();

        var (id, error) = PowerShellTools.ValidateWaitAgentId(allocatedId, false, requireAgentId: true);

        Assert.Null(error);
        Assert.Equal(allocatedId, id);
    }

    [Fact]
    public void ValidateWaitAgentId_Required_UnknownIdError_DoesNotSpeakOfSubAgentsOnly()
    {
        var (_, error) = PowerShellTools.ValidateWaitAgentId("sa-00000000", false, requireAgentId: true);

        Assert.NotNull(error);
        Assert.DoesNotContain("Sub-agents", error);
    }

    // Pending remote results: without the flag only the main agent collects
    // them; with it no call is "default", so every conversation's call does.
    [Theory]
    [InlineData("default", false, true)]
    [InlineData("sa-12345678", false, false)]
    [InlineData("sa-12345678", true, true)]
    public void SeesRemoteConsoles(string agentId, bool requireAgentId, bool expected)
    {
        Assert.Equal(expected, RemoteConsoleTools.SeesRemoteConsoles(agentId, requireAgentId));
    }
}