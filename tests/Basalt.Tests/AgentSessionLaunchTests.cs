using Basalt.Workspace.Ai.Agents;

namespace Basalt.Tests;

/// <summary>How a program the IDE found is started, on Windows in particular, where npm installs shims.</summary>
public sealed class AgentSessionLaunchTests
{
    private const string NpmShim = """
        @ECHO off
        GOTO start
        :start
        SETLOCAL
        CALL :find_dp0
        IF EXIST "%dp0%\node.exe" (
          SET "_prog=%dp0%\node.exe"
        ) ELSE (
          SET "_prog=node"
        )
        endLocal & goto #_undefined_# 2>NUL || title %COMSPEC% & "%_prog%"  "%dp0%\node_modules\@github\copilot\index.js" %*
        """;

    [Fact]
    public void An_npm_shim_is_started_as_node_and_its_script_so_no_shell_reads_the_arguments()
    {
        var command = AgentCommandLine.Resolve(
            @"C:\Users\a b\AppData\Roaming\npm\copilot.cmd",
            ["--additional-mcp-config", """{"mcpServers":{"x":"a & calc"}}"""],
            isWindows: true,
            exists: _ => false,
            readShim: _ => NpmShim);

        Assert.Equal("node", command.FileName);
        Assert.Null(command.RawArguments);
        Assert.EndsWith("index.js", command.Arguments[0]);
        Assert.Contains("node_modules", command.Arguments[0]);
        Assert.Equal("""{"mcpServers":{"x":"a & calc"}}""", command.Arguments[2]);
    }

    [Fact]
    public void A_node_beside_the_shim_is_the_one_used()
    {
        var command = AgentCommandLine.Resolve(
            @"C:\npm\gemini.cmd", [], isWindows: true, exists: path => path.EndsWith("node.exe"), readShim: _ => NpmShim);

        Assert.EndsWith("node.exe", command.FileName);
    }

    [Fact]
    public void A_cmd_that_is_not_a_shim_goes_through_cmd_exe_with_plain_arguments_quoted()
    {
        var command = AgentCommandLine.Resolve(
            @"C:\tools\run agent.cmd", ["--flag", "two words"], isWindows: true, exists: _ => false, readShim: _ => "@echo hi");

        Assert.Equal("cmd.exe", command.FileName);
        Assert.Equal("""/d /s /c ""C:\tools\run agent.cmd" "--flag" "two words"" """.Trim(), command.RawArguments);
    }

    [Theory]
    [InlineData("a\" & calc")]
    [InlineData("%PATH%")]
    [InlineData("x | y")]
    [InlineData("a > b")]
    [InlineData("^")]
    [InlineData("line\nbreak")]
    [InlineData(@"ends\")]
    public void An_argument_cmd_exe_would_reinterpret_is_refused_not_quoted(string argument)
    {
        Assert.Throws<NotSupportedException>(() => AgentCommandLine.Resolve(
            @"C:\tools\agent.cmd", [argument], isWindows: true, exists: _ => false, readShim: _ => "@echo hi"));
    }

    [Fact]
    public void An_exe_is_started_directly_and_a_ps1_through_powershell_and_other_systems_change_nothing()
    {
        var exe = AgentCommandLine.Resolve(@"C:\a\codex.exe", ["x y"], true, _ => true, _ => null);
        Assert.Equal(@"C:\a\codex.exe", exe.FileName);
        Assert.Equal(["x y"], exe.Arguments);

        var script = AgentCommandLine.Resolve(@"C:\a\codex.ps1", ["x"], true, _ => true, _ => null);
        Assert.Equal("powershell.exe", script.FileName);
        Assert.Equal(["-NoProfile", "-File", @"C:\a\codex.ps1", "x"], script.Arguments);

        var unix = AgentCommandLine.Resolve("/usr/bin/x.cmd", ["a & b"], false, _ => true, _ => null);
        Assert.Equal("/usr/bin/x.cmd", unix.FileName);
        Assert.Equal(["a & b"], unix.Arguments);
    }
}
