# Basalt MCP server

A [Model Context Protocol](https://modelcontextprotocol.io) server for Visual Basic .NET
workspaces. It gives Claude, Codex, ChatGPT and any other MCP client the compiler's own answers:
diagnostics, navigation, refactorings, Razor for Visual Basic, builds, tests, Git, NuGet and SQLite.

It runs in two ways:

- **Inside the IDE.** Tools > Claude Code and Tools > Codex start the vendor's command line in a
  terminal, already connected. The agent sees unsaved text, the selection and the open files, and
  every edit is shown before and after in the Assistant panel for you to accept or reject.
- **On its own**, as `basalt-mcp`, over standard input/output or HTTP. There is no review here:
  the client asks for your approval.

> Point it only at projects you trust. Opening a project evaluates its MSBuild files, which can
> run code, even when the server is read only.

## Inside the IDE

Install Claude Code or Codex (the command line, or the VS Code extension, which contains it).
Tools > Sign In to Claude and Sign In to ChatGPT open the vendor's own OAuth page in the browser;
the vendor's program keeps the tokens and Basalt never sees them.

- The server listens on 127.0.0.1 only, on a random port, with a random token for each window.
- Accepted files are saved, because agents build from disk. A file that already had unsaved edits
  of yours is changed in the editor and left for you to save; the agent is told.
- Claude Code runs without its own Edit and Write tools and Codex in its read-only sandbox, so
  edits go through the review. A shell command, a move, a deletion or a Git operation you approve
  in the agent is not shown as a diff.

## On its own

```
dotnet build src/Basalt.Mcp -c Release
```

| Option | |
|---|---|
| `--root <folder>` | file tools cannot leave this folder; default: the current one |
| `--solution <file>` | `.sln`, `.slnx` or `.vbproj`; default: found in the root |
| `--allow write,execute,network` | default: read only. `all` is all three |
| `--http [<host>:]<port>` | Streamable HTTP at `/mcp` instead of standard input/output |
| `--public-url <https>` | OAuth sign-in for web clients, at this address |
| `--allowed-host`, `--allowed-origin` | further host names and browser origins |

`write` changes files and the local repository. `network` searches NuGet and fetches, pulls and pushes.

**`execute` is permission to run any code as you.** It covers builds, tests, your program, one-line
Visual Basic and SQL. Code can write outside the root and use the network, and SQL can open other
databases, whatever the other two permissions say.

**Claude Code**

```
claude mcp add basalt -- /path/to/basalt-mcp --root /path/to/solution --allow write,execute
```

**Claude Desktop** (`claude_desktop_config.json`)

```json
{
  "mcpServers": {
    "basalt": {
      "command": "/path/to/basalt-mcp",
      "args": ["--root", "/path/to/solution", "--allow", "write,execute"]
    }
  }
}
```

**Codex** (`~/.codex/config.toml`)

```toml
[mcp_servers.basalt]
command = "/path/to/basalt-mcp"
args = ["--root", "/path/to/solution", "--allow", "write,execute"]
tool_timeout_sec = 600
```

**OpenAI Responses API**: a tool of type `mcp` with `server_url` set to the public `/mcp` address and
`authorization` set to the token.

### ChatGPT and Claude on the web

They reach the server from their own machines, so it needs a public HTTPS address (a tunnel or a
reverse proxy to the local port), and they sign in with OAuth:

```
export BASALT_MCP_TOKEN="$(openssl rand -hex 32)"
basalt-mcp --root /path/to/solution --http 8080 --public-url https://basalt.example.com
```

Add `https://basalt.example.com/mcp` as a custom connector. A page of the server opens, names the
app and the address access goes to, and asks for the token above once. The app then receives its
own tokens: one hour, renewed for up to thirty days from the last use.

- OAuth 2.1 with PKCE (S256), dynamic client registration, resource indicators, rotating refresh
  tokens and revocation. A refresh token used twice ends that sign-in.
- Everything is in memory: restarting the server signs every client out.
- Whoever signs in has all the permissions the server was started with. Start with read only.

## Protocol

Revisions 2026-07-28 (stateless), 2025-11-25, 2025-06-18, 2025-03-26 and 2024-11-05. Tools,
resources, prompts, completion, progress and cancellation are supported; `search` and `fetch` have
the shape ChatGPT asks for. `subscriptions/listen` and debugger tools are not.

Files that may hold secrets (`.env`, keys, certificates) and paths outside the root are refused.
