using CodexAgentMonitor.Core;

namespace CodexAgentMonitor.Tests;

public sealed class AgentDisplayNameTests
{
    [Theory]
    [InlineData("idd_factory_worker_b0006_0003", "/root/path_name", "Scout", "analysis", "Idd factory worker b0006 0003")]
    [InlineData(null, "/root/idd_factory_root_b0006/idd_factory_worker_b0006_0003", "Scout", "analysis", "Idd factory worker b0006 0003")]
    [InlineData(null, "/root/worker", "Scout", null, "Worker")]
    [InlineData(null, "/root/level-up", null, null, "Level up")]
    [InlineData(null, "root/build", "Builder", "worker", "Builder")]
    [InlineData(null, "root/scout", "Scout", "analysis", "Scout")]
    [InlineData(null, "/root/00000000-0000-0000-0000-000000000001", "Scout", "analysis", "Scout")]
    [InlineData(null, null, null, "analysis", "analysis")]
    [InlineData(null, null, null, null, "agent-id")]
    public void NamedCodexPathsTakePrecedenceWithoutChangingLegacyNames(string? taskName,
        string? path, string? nickname, string? role, string expected)
    {
        Assert.Equal(expected, AgentDisplayName.Resolve("agent-id", "parent-id", nickname, role, path, taskName));
    }

    [Fact]
    public void RootAgentKeepsItsOwnName()
    {
        Assert.Equal("Coordinator", AgentDisplayName.Resolve("root", null, "Coordinator", null, "/root", null));
        Assert.Equal("Main agent", AgentDisplayName.Resolve("root", null, null, null, null, null));
    }
}
