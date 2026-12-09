# Hubris

[![ci](https://github.com/Shadowinger/Hubris/actions/workflows/ci.yml/badge.svg)](https://github.com/Shadowinger/Hubris/actions/workflows/ci.yml)

**Website:** [hubris.krikava.dev](https://hubris.krikava.dev) shows how it works, with the numbers and the install steps.

MCP gateway. One stdio server that sits between an MCP client (Claude Desktop, Claude Code, Codex, Cursor, VS Code)
and all the MCP servers you actually use, local child processes and remote (HTTP) servers alike. It caches
their tool definitions so nothing has to be spawned or connected at startup, keeps most of their tools out of
the model's context until they are needed, blocks destructive calls in Safe mode and asks you in a desktop app
before letting them through.

.NET 10, Native AOT, no reflection, no runtime to install. A desktop app (Avalonia) does configuration,
takeover of existing client configs, live call view and approvals.

![Hubris desktop app: 11 of 368 tools in the model's context, one blocked call, the sign-in state of each server and the live call log with its inspector](docs/hubris-dashboard.png)

**Get it:** download the app or the hub from the [releases page](https://github.com/Shadowinger/Hubris/releases)
and follow [Install](#install), or build it from source. **No telemetry:** Hubris talks only to the MCP servers you
configured, to their sign-in servers and, when you search in the desktop app, to the public MCP registry.

**Contents:** [Numbers](#numbers) · [How it works](#how-it-works) · [Install](#install) · [Usage](#usage) ·
[Command line](#command-line) · [Desktop app](#desktop-app) · [Tests](#tests) · [Layout](#layout) · [Status](#status)

## Numbers

Measured on an M-series Mac with the 4 bridges from my own `~/.hubris/config.json`
(filesystem, playwright, figma, one node server), 52 tools in total.

| | without Hubris | with Hubris |
|---|---|---|
| `tools/list` sent to the model | 52 tools, 38 444 bytes (~9 600 tokens) | 3 tools, 1 558 bytes (~390 tokens) in `--compact` mode |
| context used after unlocking the tools a task needs | all 52 | 13 of 52, ~1 800 tokens (81 % less, from `hub_status` on a real session) |
| time until `tools/list` is answered | ~1.8 s (every bridge spawned via `npx`) | 72 ms (definitions served from the SQLite cache, bridges spawned on first call) |
| MCP server processes after start | 4 (one per server) | 0 (bridges start lazily; 1 of 4 running after a typical session) |
| server binary | | 9.5 MB, starts in ~50 ms, ~13 MB RSS in steady state |

The token numbers are bytes/4 estimates. The second row comes from a live session where the model
searched for and unlocked 10 bridged tools; the rest stayed off the list.

## How it works

```
client ──stdio──▶ Hubris ──stdio──▶ bridge 1 (npx …)
                    │    ──stdio──▶ bridge 2
                    │    ──https──▶ bridge 3 (remote MCP server, Streamable HTTP or SSE)
                    └──unix socket──▶ Hubris.Desktop (approvals, dashboard, config)
```

### Compact context

With `--compact` the model sees three tools: `hub_status`, `mcp_search_tools` and `mcp_execute_tool`. It
searches by keyword, the matches get unlocked (`notifications/tools/list_changed`), and it calls them directly
or through `mcp_execute_tool {toolName, arguments}`.

`Lock` in the desktop app puts them away again, and so does the hub itself: an unlocked tool that has not been
called for `--auto-lock` seconds (default 600) is hidden again with a `tools/list_changed`, so the context cost
of a long session drifts back to the three core tools instead of growing with every search.

### Resources and prompts

A bridge's resources, resource templates and prompts are passed through:

- `resources/list` and `resources/templates/list` merge every bridge's lists.
- `resources/read` is routed to the bridge that listed the URI (or whose template prefix matches), and its
  text goes through DLP.
- Prompts carry the bridge prefix (`notion__summarize`) and `prompts/get` strips it.

They are cached next to the tools, so they are listed without starting anything, and refreshed on the server's
list_changed notifications.

### Tool cache

Bridge tool definitions are stored in `~/.hubris/cache.db`, keyed by command, args and env key names (url,
transport and header names for a remote server), with a TTL (`--cache-ttl`, default 24 h). On the next start
the definitions are served from the cache; the child process is only started, or the remote session only
opened, on the first real call to one of its tools.

- A bridge that is not in the cache is started at once, and the hub waits at most 2 s for it. One that is
  slower joins later and its tools are announced with `tools/list_changed`, so a slow or broken server does not
  hold up the client.
- A bridge that could not start is named, with the reason, in `hub_status` (`failed=…`) and in the desktop
  app's call list.
- A child that exits is started again by the next call. After four exits in a row without an answer its tools
  are withdrawn until Clear cache or a restart.

### Remote servers

A bridge with a `url` instead of a `command` is reached over HTTP: Streamable HTTP (POST per message, JSON or
event-stream answers, `Mcp-Session-Id`) by default, the older HTTP+SSE pair with `"transport": "sse"` (its
announced endpoint must be on the server's own origin).

- Headers from the config go on every request, so a bearer token or API key works.
- A bridge with headers or an auth block must be `https` (plain `http` only to this machine), or it is not
  started.
- Redirects are not followed: the headers would go to another host. The error names the target.
- Answers are capped at 64 MB, like a child's lines, and Brotli is not accepted as a response encoding.
- An expired session is reopened on the next call, and the server's tools stay listed in between.
- A server that answers 401 without an auth block fails the call with a hint to add a header or an auth block.

### OAuth

A bridge with `"auth": { "type": "oauth" }` signs in through the browser. Hubris discovers the authorization
server (RFC 9728 → RFC 8414), registers itself dynamically when the server allows it (or uses
`clientId`/`clientSecret` from the block), and runs the authorization-code flow with PKCE against a loopback
listener on 127.0.0.1.

Where the token lives:

- macOS: one login-keychain item (service `com.hubris.mcp.oauth`, account `vault`) holding every provider's
  token, read once per hub and updated in place. The hub never shows a Keychain dialog: when the Keychain would
  need one (the item was created by a different build of the binary), the token is kept in the 0600 file
  instead and stays there, so every hub reads the same copy.
- Windows: the Credential Manager.
- Elsewhere: a 0600 file under `~/.hubris/tokens`.
- Never in `config.json` or the cache database.

How it is kept alive:

- A token inside 60 s of expiry is refreshed before use, a 401 triggers one refresh and retry, and concurrent
  calls share one refresh.
- Every 5 minutes an idle hub refreshes any token within 10 minutes of expiry, so refresh tokens with an idle
  timeout keep living.
- Several hubs share the token: a lock file per provider lets one of them refresh while the others wait and
  take the rotated token, because a refresh token used twice gets the whole grant revoked.
- A refresh token the server rejects with `invalid_grant` is dropped and the bridge shows as expired until the
  next Connect.

For a stdio bridge the token goes into the child's environment under `auth.env` right before the lazy spawn.
The desktop app's Connections card shows the state per bridge with Connect / Disconnect (Disconnect is sent to
every running hub, and a hub that finds the token gone from the store stops using its copy); the same goes over
the control socket as `oauth_start`, `oauth_revoke` and the `oauth_changed` event.

### Safe mode

Tools are classified read-only / mutating / destructive from their annotations. A tool that is not read-only
and whose name says deletion, deploy, permission grant, secrets or payment (the Auto-mode list) is treated as
destructive too, because most servers send no annotations.

- **Read-only** calls pass.
- **Mutating** calls have their argument values scanned: every string in the call, joined the way a shell
  would see them. So `{"command":"rm","args":["-rf","/"]}`, the same with `args` written before `command`, a
  tab or a quoted binary all read the same as `rm -rf /`. A command split over several plain strings in an
  unusual order is not put together. The scan looks for things like `rm` with a recursive flag in any spelling
  (`-r`, `-rf`, `-v -R`, `--recursive`), `DROP TABLE`, `DELETE`/`UPDATE` without `WHERE`, `git push --force`.
- **Destructive** calls are blocked.

Every pattern has a match timeout, and a timeout counts as a hit. A blocked call waits for Approve / Deny in the
desktop app (`--approval-timeout`, default 120 s) and fails with `[SAFE MODE BLOCKED]` if nobody answers, or at
once when no client that may approve is attached. "Remember for this session" covers a tool's declared risk,
never an argument-pattern hit.

### Auto mode

`--mode=auto`, or the Auto button per hub. Modelled on Claude Code's auto mode, with fixed rules where Claude
Code uses a classifier model. Everything runs without asking, including tools a server marks destructive,
except:

- a call whose arguments match a danger pattern: the Safe-mode list plus discarding git work,
  `terraform`/`pulumi`/`cdk destroy`, `--prod` deploys and migrations, cloud mass deletion, IAM and repository
  permission grants, flags like `--insecure`;
- for a tool that is not read-only, a name that says deletion, deploy or migration, permission grant,
  secrets/DNS/certificates/firewall, or payment.

Pushing to the default branch is allowed; force push is not. A blocked call is not put in front of you: it
returns `[AUTO MODE BLOCKED]` with the rule it matched, so the model takes another route. After 3 blocked calls
in a row or 20 in total the next blocked call waits for Approve / Deny, and an approval lets auto mode decide
alone again. A tool allowed with "Remember for this session" is no longer blocked by its name, and a tool
denied that way stays denied in Safe and Auto mode alike.

### Bypass mode

`--mode=bypass`. No checks and no prompts. The one exception, as in Claude Code: `rm` on `/`, the home
directory (as `~`, `$HOME` or spelled out) or a system directory still waits for approval, in Auto mode too.

### DLP

Tool output is scanned and the values are masked before they reach the model. What is read: text blocks, the
text of embedded resources and `structuredContent`; other fields of a result are passed on as the server sent
them. What is looked for:

- API keys and `key=value` / `"key": "value"` secrets (password, token, secret, api key and the like, also as
  `DATABASE_PASSWORD=`, and as a property of that name in `structuredContent`);
- the password in a URL (`postgres://user:…@host`);
- bearer tokens and JWTs;
- private keys, also one cut off before its END line;
- Slack tokens;
- card numbers (Luhn-checked, starting with 2 to 6; a number of more than 16 digits written without spaces is
  taken for an id);
- IBANs (mod-97-checked);
- Czech birth numbers written with a slash.

Each pattern has 2 s per text; a text that makes one run longer is withheld whole instead of passed on
unscanned.

### Takeover

The desktop app scans the MCP configs of:

- Claude Desktop;
- Claude Code, including per-project entries in `~/.claude.json`;
- Codex (`~/.codex/config.toml`, or `$CODEX_HOME`; the Codex CLI, the ChatGPT desktop app and the IDE
  extension share it);
- Cursor, Windsurf and VS Code;
- project-level `.mcp.json`, `.cursor/mcp.json`, `.vscode/mcp.json` and `.codex/config.toml`.

It imports the servers (commands and `url` entries, with their headers) into `~/.hubris/config.json` and
rewrites the client config so that it points at Hubris only.

- A snapshot and a whole-file backup go to `~/.hubris/backups/` (0600, never next to a project file; the
  newest 5 backups per file are kept).
- A second takeover adds to the snapshot what the user added in between.
- Restore puts it all back, with the client closed. A Restore that has only a whole-file backup left first
  saves the file it replaces.
- Symlinked configs are written through the link.

## Install

### Download

There are two ways to get it: the command line alone, or the desktop app with the hub inside.

**Command line** (macOS on Apple Silicon, Linux x64). One line installs the hub for your user:

```bash
curl -fsSL https://raw.githubusercontent.com/Shadowinger/Hubris/main/install.sh | sh
```

[install.sh](install.sh) takes the latest release, checks the archive against `SHA256SUMS`, unpacks it into
`~/.hubris/bin` and puts a `hubris` launcher into `~/.local/bin`.

- Running it again updates.
- `HUBRIS_VERSION=1.7.0` in front of `sh` picks a version. The macOS archive for this install is in releases
  from 1.5.0 on.
- `rm -rf ~/.hubris/bin ~/.local/bin/hubris` removes it.
- On macOS there is nothing to unblock: a file fetched by curl carries no download mark.
- This install has no desktop app; what the [commands](#command-line) can do without one is described there.

**Desktop app** (macOS on Apple Silicon). Download `Hubris-<version>-macos-arm64.zip` from the
[releases](https://github.com/Shadowinger/Hubris/releases), unzip, move `Hubris.app` to `/Applications`, then
clear the download mark. The app is not signed with an Apple developer certificate, so without this step macOS
refuses to open it:

```bash
xattr -dr com.apple.quarantine /Applications/Hubris.app
```

Open the app, go to the configurator, press Scan and then Import & hijack for each client (quit the client
first). The hub itself is `/Applications/Hubris.app/Contents/MacOS/Hubris`. Keep the app and the hub in that one
folder: the hub takes approvals only from the desktop app next to it.

**Windows.** Unpack `Hubris-<version>-windows-x64.zip` anywhere and register the hub with a client as shown
below. There is no desktop app for Windows, and the hub cannot take approvals there (see [Status](#status)).

Each release carries these files:

| File | What is in it |
|---|---|
| `Hubris-<version>-macos-arm64.zip` | `Hubris.app`: the desktop app with the hub inside |
| `Hubris-<version>-macos-arm64-cli.tar.gz` | the hub alone, what `install.sh` fetches on macOS |
| `Hubris-<version>-linux-x64.tar.gz` | the hub, what `install.sh` fetches on Linux |
| `Hubris-<version>-windows-x64.zip` | the hub |
| `SHA256SUMS` | to check a download by hand: `shasum -a 256 -c SHA256SUMS` in the folder with the files |

### Build from source

Requirements: .NET SDK 10. On macOS the Xcode command line tools (for the linker).

```bash
dotnet publish src/Hubris -c Release
# -> src/Hubris/bin/Release/net10.0/<rid>/publish/Hubris
```

### Register it with a client

```bash
Hubris --install-claude --compact        # Claude Desktop (writes claude_desktop_config.json, keeps a .bak)
claude mcp add hubris -- /path/to/Hubris --stdio --compact    # Claude Code
Hubris --install-codex --compact         # Codex: CLI, ChatGPT desktop app, IDE extension (writes ~/.codex/config.toml)
Hubris --install-vscode --compact        # .vscode/mcp.json in the current directory
```

Or let the desktop app do it: open the configurator, Scan, Import & hijack. Quit the client first, the app
refuses to rewrite the config of a running client.

Codex notes:

- Only the `[mcp_servers.hubris]` table is written; the rest of `config.toml` stays byte for byte.
- The entry lists in `env_vars` the variables the imported servers were given, because Codex hands a server
  only the variables it is told to.
- It sets no `tool_timeout_sec`: Codex enforces that value to the second and has no such limit without it
  (measured on 0.174: a 240 s call passes, as does a call that waits 80 s for Approve/Deny), so a value there
  would only cut calls off.
- An `env` table or a `tool_timeout_sec` you put on the Hubris entry yourself is kept when the hub is
  registered again.
- A server Codex read its token for from a variable (`bearer_token_env_var`, `env_http_headers`) becomes a
  bridge header with `${NAME}`. A `codex mcp login` sign-in is not transferable: such a server signs in again
  through Hubris.
- Codex does not re-list tools when a server announces a change unless `[features] mcp_tool_list_changed = true`
  is set, so use `--compact` with it: the three tools never change and everything else is reached through
  `mcp_search_tools` / `mcp_execute_tool`.
- Not taken over: servers written as one inline value at the top of the file (`mcp_servers = { … }`), profile
  files and managed config layers, and the servers the ChatGPT desktop app runs from inside its own bundle
  (`node_repl`, behind its browser and computer use). The app writes those entries itself and hands them pipes
  at run time, so they stay where they are.

### Bridges

Bridges live in `~/.hubris/config.json` (mode 0600):

```json
{
  "bridges": [
    { "name": "fs", "command": "npx", "args": ["-y", "@modelcontextprotocol/server-filesystem", "/Users/me/dev"] },
    { "name": "gh", "command": "npx", "args": ["-y", "@modelcontextprotocol/server-github"],
      "env": { "GITHUB_TOKEN": "${GITHUB_TOKEN}" } },
    { "name": "linear", "url": "https://mcp.linear.app/mcp",
      "headers": { "Authorization": "Bearer ${LINEAR_TOKEN}" } },
    { "name": "legacy", "url": "https://old.example.com/sse", "transport": "sse" },
    { "name": "notion", "url": "https://mcp.notion.com/mcp", "auth": { "type": "oauth" } },
    { "name": "supabase", "command": "npx", "args": ["-y", "@supabase/mcp-server-supabase"],
      "auth": { "type": "oauth", "issuer": "https://mcp.supabase.com/mcp", "env": "SUPABASE_ACCESS_TOKEN" } }
  ]
}
```

- **Names.** Bridged tools show up as `fs__read_file`, `gh__create_issue`, `linear__create_issue` and so on. A
  bridge name is letters, digits, `-` and `_`, without a double underscore.
- **Placeholders.** `${NAME}` in env and header values is read from the hub's environment at start; the file
  keeps the placeholder.
- **On the command line.** Bridges can also be given with `--bridge=name:command arg…` or
  `--bridge=name:https://host/mcp "Authorization: Bearer …"` (`sse:https://…` for the older transport).
- **The `auth` block** takes `provider` (secret-store account, default the bridge name; two bridges naming the
  same provider share one login), `issuer` (the MCP server URL to discover from; required for a stdio bridge),
  `clientId` / `clientSecret` (otherwise dynamic registration), `scope`, and `env` (stdio only: the variable the
  child reads the token from). Servers added from the list below sign in on their own; for a hand-written
  bridge press Connect in the desktop app once. Refreshes happen in the background and never open a window.

The desktop configurator has a "Known remote servers" list: 54 servers from the Claude connector directory
(`catalog/remote-servers.json`, Notion, Linear, Atlassian, Stripe, Slack, Figma, Supabase and so on). Each is
added to `config.json` with one click as a URL bridge with an OAuth block; running hubs load it at once and one
of them opens the browser sign-in right away, unless the server already answers without one. The search box
next to it queries the public registry at registry.modelcontextprotocol.io and lists every entry that has a
remote endpoint.

## Usage

```
Hubris --stdio [--compact] [--mode=safe|auto|bypass] [--approval-timeout=120] [--auto-lock=600] [--cache-ttl=24h]
       [--no-cache] [--no-control] [--control-trust-all] [--verbose]
       [--bridge=<name>:<command> [args…]]… [--bridge=<name>:<url> ["Header: value"…]]…
Hubris --version | --help
```

Built-in tools: `hub_status`, `git_smart_status`, `fs_read_head`, `mcp_search_tools`, `mcp_execute_tool`.

`HUBRIS_HOME` moves the whole state directory.

### The control socket

The control socket is `~/.hubris/run/<pid>.sock`; the desktop app finds running hubs through it. These commands
are available over it: `get_status`, `list_tools`, `set_mode`, `approve`, `deny`, `forget`, `reveal`, `lock`,
`clear_cache`, `reload_config`, `shutdown`, `oauth_start`, `oauth_revoke`.

The socket is 0600. The commands that change what the hub does (mode, approvals, locks, cache, config, OAuth,
shutdown) are accepted only from the `Hubris.Desktop` binary in the hub's own folder (the same bundle or
install), compared by the full path the kernel reports for the peer. The bridges and shell tools the hub itself
runs are the same user, so a plain `nc -U` from a tool call, or a program that is merely named like the app, is
refused.

- A hub that had no desktop app next to it when it started (the `install.sh` install, a server) accepts those
  commands from nobody, so a program copied to that empty path gains nothing.
- `--control-trust-all` lifts the check for tests, scripts and a desktop app run from another folder.
- A same-user attacker who can replace that binary or inject code into it still wins; that is the limit of a
  local gateway.

## Command line

The same binary answers a few commands when its first argument is one of them. They find the running hubs in
`~/.hubris/run` and talk to them over the control socket; `bridge` edits `~/.hubris/config.json`.

```
Hubris status                                      every running hub, see below
Hubris tools [text]                                the tools of a hub and what each costs in tokens; text filters by name
Hubris watch                                       calls, approval requests and mode changes as they happen, until Ctrl+C
Hubris mode safe|auto|bypass                       switch the mode of the running hubs
Hubris approve <id> | deny <id>                    decide a waiting call; the id is shown by status and watch
Hubris bridge list
Hubris bridge add <name> <command> [arg…]          a local server
Hubris bridge add <name> <url> ["Header: value"…]  a remote one (sse:<url> for the older transport)
Hubris bridge remove <name>
```

`--pid=N` after `status`, `tools`, `watch` or `mode` picks one hub instead of all of them.

```
$ Hubris status
hub 71054 · Claude Code 2.1.325 · Safe mode · up 7 h 1 min · Hubris 1.7.0
  folder    /Users/me/project
  context   11 of 368 tools listed, 5,043 of 180,691 tokens
  policy    1 blocked, 3 masked
  bridges   7 configured, 5 running
  failed    fs: bridge 'fs' exited with code 1
  sign-in   notion: connected
  waiting   71054-3  fs__run  [SAFE MODE BLOCKED] Tool='fs__run' Risk=Mutating Matched: rm -rf.
```

- `status`, `tools`, `watch` and `bridge` work with every hub.
- `mode`, `approve` and `deny` are refused unless the hub runs with `--control-trust-all`, for the reason given
  under [The control socket](#the-control-socket): a shell tool the model drives can run this binary as well,
  so a hub that took `Hubris mode bypass` from any process would let the model switch its own guard off.
- Where there is no desktop app (Linux, a server), start the hub with that flag to approve from a terminal,
  knowing what it opens. A `watch` that is running then counts as somebody who can approve, so blocked calls
  wait for it.
- A bridge added here applies from the next hub start.
- An OAuth sign-in is started from the desktop app, and `bridge add` writes no `auth` block: add a server that
  needs one in the app or in the file.

With the desktop app the binary is inside it: `alias hubris=/Applications/Hubris.app/Contents/MacOS/Hubris`.
`install.sh` sets up `hubris` on its own.

## Desktop app

```bash
dotnet publish src/Hubris.Desktop -c Release
build/bundle-macos.sh                 # macOS: publishes both and writes artifacts/Hubris.app
build/bundle-macos.sh --no-publish    # bundle the existing publish output
```

The sidebar lists running hubs (a hub built from an older version is marked). Per hub:

- the Safe / Auto / Bypass switch;
- pending approvals with a remember checkbox;
- telemetry: calls, blocked, DLP redactions, cache hits, bridges running, context cost;
- the live call log with a request/response inspector;
- the tool list with Lock / Unlock / Forget.

The configurator tab does client config scan / hijack / restore, edits `config.json`, and can launch a test
instance.

The Dark / Light switch at the bottom of the sidebar changes the theme. Dark is the default; the choice is kept
in `~/.hubris/desktop-theme`.

The bundle is ad-hoc signed without the hardened runtime on purpose: library validation would reject the
Skia/HarfBuzz dylibs. Set `CODESIGN_IDENTITY` for a real signature.

## Tests

```bash
tests/run.sh                        # unit tests, warning-free AOT publish, e2e over stdio, control socket and the commands
dotnet test tests/Hubris.Tests      # unit tests only
```

265 xUnit tests and 127 end-to-end checks against a published binary:

| Suite | Checks | What it drives |
|---|---|---|
| `tests/e2e/control_test.py` | 83 | the hub over stdio and the control socket, with a Python stdio echo server as bridge |
| `tests/e2e/cli_test.py` | 31 | the commands, against real hubs |
| `tests/e2e/http_test.py` | 10 | a remote bridge, with a Python Streamable HTTP server |
| `tests/e2e/install_test.sh` | 3 | `install.sh`, with a packed build |

Both projects publish with `TreatWarningsAsErrors` and zero IL/AOT warnings. More in
[tests/e2e/README.md](tests/e2e/README.md).

## Layout

```
src/Hubris.Core      protocol, transport, security, DLP, tool cache, engine, control channel, client config scan
src/Hubris           the server: one line that calls HubHost.RunAsync in the core, so another host can build an edition on it
src/Hubris.Desktop   Avalonia 12 app
tests/Hubris.Tests   xUnit
tests/e2e            python e2e
catalog/             the known remote servers
build/               macOS bundle script, icon renderer
brand/               icon, mark, wordmark
docs/                the screenshot above
install.sh           the one-line installer
```

## Status

CI runs the unit tests, the warning-free Native AOT publish and the e2e suites on macOS, Ubuntu and Windows (the
control-socket and command suites skip Windows, where CPython has no AF_UNIX and the commands are not tested).

The desktop app is used on macOS only. On Windows the hub cannot tell which program is on the other end of the
control socket, so without `--control-trust-all` it accepts no approval and Safe mode can block but not ask.

Version 1.7.0. MIT license. Changes are in [CHANGELOG.md](CHANGELOG.md); to report a hole, see
[SECURITY.md](SECURITY.md).
