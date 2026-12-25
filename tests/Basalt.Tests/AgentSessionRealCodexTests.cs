using Basalt.Shell.Agents;
using Basalt.Workspace.Ai.Agents;

namespace Basalt.Tests;

/// <summary>The real `codex app-server`, with a home of its own, so no sign-in of the user is read and no model is called.</summary>
public sealed class AgentSessionRealCodexTests
{
    [Fact]
    public async Task The_real_program_takes_the_overrides_and_without_an_account_asks_to_sign_in()
    {
        var program = AgentProgram.Find(AgentKind.Codex);
        Assert.SkipWhen(program is null, "Codex is not installed.");

        var home = Directory.CreateTempSubdirectory("basalt-codex-home-").FullName;
        var work = Directory.CreateTempSubdirectory("basalt-codex-work-").FullName;

        try
        {
            var connection = new AgentConnection("http://127.0.0.1:1/mcp", "dummy", ["read_file"]);
            var environment = new Dictionary<string, string>(AgentProgram.EnvironmentOf(connection))
            {
                ["CODEX_HOME"] = home,
                ["HOME"] = home,
                ["USERPROFILE"] = home
            };

            IReadOnlyList<string> arguments = ["app-server", .. AgentProgram.CodexServerOverrides(connection)];
            var transport = ProcessAgentTransport.Start(new AgentLaunch(program!, arguments, work, environment));
            await using var session = new CodexAppServerSession(transport, new CodexSessionOptions(work));

            var failure = await Assert.ThrowsAsync<AgentSignInRequiredException>(() => session.StartAsync(default)).WaitAsync(TimeSpan.FromSeconds(60));

            Assert.Contains("ChatGPT", failure.Message);
        }
        finally
        {
            foreach (var folder in new[] { home, work })
            {
                try { Directory.Delete(folder, recursive: true); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }
    }
}
