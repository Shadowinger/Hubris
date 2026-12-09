# Changelog

## 1.7.0

**Desktop app**

- A light theme beside the dark one, with a Dark / Light switch at the bottom of the sidebar. Dark stays the default;
  the choice is kept in `~/.hubris/desktop-theme`.
- The app's colours are named once, each with a dark and a light value, instead of being written into every view.
  The dark values are the ones the app had.

## 1.6.0

**Codex**

- Codex is a client like the others: its `~/.codex/config.toml` (or `$CODEX_HOME`), which the Codex CLI, the ChatGPT
  desktop app and the IDE extension share, is scanned, imported, taken over and restored, and so are project-level
  `.codex/config.toml` files. Only the `[mcp_servers…]` tables are cut out and put back; comments, order and every
  other setting stay as written.
- `--install-codex` (and a Codex card in the configurator) registers the hub with Codex.
- The entry Hubris writes lists in `env_vars` the variables the imported servers were given (Codex hands a server only
  the variables it is told to); an `env` table or `tool_timeout_sec` set on the entry by hand survives a re-register.
- The servers the ChatGPT desktop app runs from its own bundle (`node_repl`) are neither imported nor cut out.
- `config.json` no longer carries an `IsRemote` line per bridge (a computed value that was written by mistake).
- A hub started by Codex is shown as "Codex" with its version.

## 1.5.1

**Security**

- Safe mode: the argument scan no longer depends on the key order (`{"args":["-rf","/"],"command":"rm"}` reads like
  `rm -rf /`, in Bypass mode too); `rm -r` is caught without a force flag and `dd` with `of=` first; a tool that is not
  read-only and whose name says deletion, deploy, permission grant, secrets or payment waits for approval, as it is
  blocked in Auto mode.
- DLP: an object under `data` is read (only a string there is base64), a property named like a secret is masked
  (`{"password": "…"}` in `structuredContent`), a private key cut off before its END line is masked, so are a password in
  a URL and a quoted value with spaces. A number is a card only if it starts with 2 to 6 and, written solid, has at
  most 16 digits: epoch milliseconds and long ids are no longer mangled.
- A hub with no desktop app next to it accepts mode and approval commands from nobody (before, any program copied to
  that path passed). `git_smart_status` no longer runs the repository's `core.fsmonitor` program or a bare repository
  hidden in a tree. A remote bridge with headers or an auth block must be `https`, or `http` to this machine.
- Restore points of project configs carry a hash of the path, so two paths that differ only in punctuation no longer
  share one; the old names are still read. Backups, snapshots and the run folder are owner-only from the first byte.
  The desktop app deletes a dead hub's socket by its pid, not by the path its descriptor names.
- The release workflow pins its actions to commits and only the publishing job may write.

## 1.5.0

**Command line**

- The hub binary answers commands: `status` (every running hub with its client, mode, context cost, blocked calls,
  failed bridges, sign-ins and waiting approvals), `tools`, `watch` (calls and approval requests as they happen),
  `mode`, `approve`, `deny`, and `bridge list|add|remove` for `config.json`.
- `mode`, `approve` and `deny` are accepted only by a hub started with `--control-trust-all`; the default is unchanged,
  only the desktop app may change what a hub does.

**Install**

- `install.sh` installs the hub alone with one line (macOS on Apple Silicon, Linux x64): latest release, checked
  against `SHA256SUMS`, into `~/.hubris/bin` with a `hubris` launcher in `~/.local/bin`.
- Releases carry a new archive for it, `Hubris-<version>-macos-arm64-cli.tar.gz`; the desktop app archive is unchanged.

## 1.4.1

**Desktop app**

- A long client or tool name no longer runs under the mode switch or out of the approval card: it is cut with an
  ellipsis and its tags stay beside it.
- Known clients are shown by a readable name (Claude Desktop, Claude Code, Claude Desktop · agent for the app's
  agent-mode proxy); the name the client gave is in the tooltip.

The hub itself is unchanged.

## 1.4.0

The first tagged release.

**The gateway**

- One stdio MCP server in front of local servers (child processes) and remote ones (Streamable HTTP and HTTP+SSE).
- Tool definitions cached in SQLite: listed without starting anything, bridges start on the first call.
- Compact context: three tools in the list until the model searches; unlocked tools are hidden again after idle time.
- Resources and prompts of the bridged servers pass through.
- A bridge that is slow to start no longer holds up the client; one that fails is named in `hub_status` and the app.

**Policy**

- Safe, Auto and Bypass modes; danger patterns over the argument values; approvals in the desktop app.
- Secrets and personal identifiers masked in tool results, embedded resources and structured content.
- Removing `/`, the home directory or a system directory waits for approval in every mode.

**Sign-in**

- OAuth 2.1 with PKCE and dynamic client registration; tokens in the OS secret store; one refresh shared by all hubs.
- 54 known remote servers can be added from the desktop app with one click.

**Desktop app (macOS)**

- Live calls, approvals, context cost, tool list, sign-in state per server.
- Takes over the MCP configs of Claude Desktop, Claude Code, Cursor, Windsurf and VS Code, and restores them.

**Known limits**

- The macOS app is not signed with an Apple developer certificate; see the README for opening it.
- On Windows and Linux only the hub is released. On Windows the hub cannot accept approvals.
