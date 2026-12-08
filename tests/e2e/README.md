# End-to-end tests

Four suites drive a published `Hubris` binary the way its users do. `tests/run.sh` runs them all after the unit
tests and the warning-free publish; each can also be run alone with the path to the binary.

    tests/run.sh            # unit tests + publish + e2e
    python3 -I tests/e2e/control_test.py [path/to/Hubris]

| Suite | Checks | What it does |
|---|---|---|
| `control_test.py` | 83 | Starts the hub with a Python echo MCP server as a bridge, drives it over stdio exactly like an MCP client and over the control socket exactly like the desktop app, and checks approvals, runtime mode switching, unlock/lock, `mcp_execute_tool`, DLP, a slow and a broken bridge, shutdown and cleanup. |
| `cli_test.py` | 31 | Runs the commands (`status`, `tools`, `watch`, `mode`, `approve`, `deny`, `bridge`) as a person would, against real hubs. |
| `http_test.py` | 10 | A remote (Streamable HTTP) bridge: cold start, cache hit, lazy connect, session end. Uses its own state directory. |
| `install_test.sh` | 3 | Packs the binary the way the release workflow does and installs it with `install.sh` into a throwaway home. |

The control-socket and command suites skip Windows, where CPython has no AF_UNIX.

## Helpers

- `echo_server.py`: a stdio MCP server with seven tools, a shell and a destructive one among them. It is the
  bridge the suites use.
- `slow_server.py`: the echo server, 5 s late, for a bridge that is slow to start.
- `http_echo_server.py`: a Streamable HTTP MCP server. It prints its port on stdout and counts what it sees
  under `GET /stats`.
- `driver.py`: a paced stdio client (one request, wait for its response) for manual poking:

      printf '%s\n' '{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-06-18"}}' \
        | python3 -I tests/e2e/driver.py /dev/stdin src/Hubris/bin/Release/net10.0/osx-arm64/publish/Hubris --stdio
