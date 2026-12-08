using Hubris.Config;

namespace Hubris.Tests;

[Collection("hubris-home")]
public class CodexConfigTests : IDisposable
{
    private readonly string _home = Directory.CreateTempSubdirectory("hubris-codex-").FullName;

    // Every snapshot/backup written by these tests must land in the temp home, never in ~/.hubris.
    public CodexConfigTests() => Environment.SetEnvironmentVariable("HUBRIS_HOME", _home);

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("HUBRIS_HOME", null);
        try { Directory.Delete(_home, recursive: true); } catch (IOException) { }
    }

    private string Write(string relative, string content)
    {
        string path = Path.Combine(_home, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content.ReplaceLineEndings("\n")); // a Windows checkout gives the samples below CRLF; the expectations say \n
        return path;
    }

    private const string Exe = "/Applications/Hubris.app/Contents/MacOS/Hubris";

    // What a real config.toml looks like: settings, a comment, servers in the middle, more settings after them.
    private const string Sample = """
        # my codex settings
        model = "gpt-5"   # the default
        approval_policy = "on-request"

        [mcp_servers.github]
        command = "npx"
        args = [
          "-y",
          "@modelcontextprotocol/server-github", # trailing comma is fine
        ]
        env_vars = ["GITHUB_TOKEN"]
        tool_timeout_sec = 300

        [mcp_servers.github.env]
        LOG = "a \"quoted\" value"
        DIR = 'C:\raw\path'

        [mcp_servers."my server"]
        url = "https://example.com/mcp"
        bearer_token_env_var = "EXAMPLE_TOKEN"
        http_headers = { "X-Team" = "core" }
        env_http_headers = { "X-Key" = "EXAMPLE_KEY" }

        [mcp_servers.off]
        command = "never"
        enabled = false

        # trust
        [projects."/Users/me/work"]
        trust_level = "trusted"

        [features]
        web_search = true
        """;

    private DetectedClient Scan() => Assert.Single(ClientConfigScanner.Scan(workspaceDir: null, home: _home, appData: _home), c => c.Kind == ClientConfigScanner.Codex);

    [Fact]
    public void Scanner_reads_codex_servers_in_the_shape_of_the_other_clients()
    {
        Write(Path.Combine(".codex", "config.toml"), Sample);
        var codex = Scan();
        Assert.Equal(["github", "my server"], codex.Servers.Select(s => s.Name)); // "off" is disabled: importing it would switch it on
        Assert.False(codex.HubrisPresent);

        var github = codex.Servers[0];
        Assert.Equal("npx", github.Command);
        Assert.Equal(["-y", "@modelcontextprotocol/server-github"], github.Args);
        Assert.Equal("a \"quoted\" value", github.Env["LOG"]);
        Assert.Equal(@"C:\raw\path", github.Env["DIR"]); // a literal string keeps its backslashes

        var remote = codex.Servers[1];
        Assert.True(remote.IsRemote);
        Assert.Equal("http", remote.Transport);
        Assert.Equal("https://example.com/mcp", remote.Url);
        Assert.Equal("core", remote.Headers["X-Team"]);
        Assert.Equal("${EXAMPLE_KEY}", remote.Headers["X-Key"]);                    // the variable is named, the secret is not copied
        Assert.Equal("Bearer ${EXAMPLE_TOKEN}", remote.Headers["Authorization"]);

        var cfg = new HubrisConfig();
        Assert.Equal(["github", "my-server"], ClientConfigHijacker.Import(codex, cfg).Added);
        Assert.Equal("codex", cfg.Bridges[0].Source);
    }

    [Fact]
    public void Takeover_cuts_only_the_server_tables_and_restore_puts_them_back()
    {
        string path = Write(Path.Combine(".codex", "config.toml"), Sample);
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        ClientConfigHijacker.Hijack(Scan(), Exe, ["--stdio", "--compact"]);

        string taken = File.ReadAllText(path);
        // Everything that is not a server table stays as it was written, comments and order included.
        Assert.StartsWith("# my codex settings\nmodel = \"gpt-5\"   # the default\napproval_policy = \"on-request\"\n\n# trust\n[projects.\"/Users/me/work\"]\ntrust_level = \"trusted\"\n\n[features]\nweb_search = true\n", taken);
        Assert.DoesNotContain("github", taken);
        Assert.EndsWith("""
            [mcp_servers.hubris]
            command = "/Applications/Hubris.app/Contents/MacOS/Hubris"
            args = ["--stdio", "--compact"]
            env_vars = ["EXAMPLE_KEY", "EXAMPLE_TOKEN", "GITHUB_TOKEN"]

            """.ReplaceLineEndings("\n"), taken); // the bridges start from the hub now, so it needs their variables; no tool_timeout_sec: Codex has no limit without one
        if (!OperatingSystem.IsWindows()) Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(path));

        var gateway = Scan();
        Assert.True(gateway.IsGateway);
        Assert.True(ClientConfigHijacker.HasRestorePoint(path));

        // Codex adds a server while Hubris holds the file; a second takeover must keep the first snapshot and add only that one.
        File.AppendAllText(path, "\n[mcp_servers.later]\ncommand = \"uvx\"\n");
        ClientConfigHijacker.Hijack(Scan(), Exe, ["--stdio"]);
        Assert.DoesNotContain("later", File.ReadAllText(path));
        Assert.DoesNotContain("tool_timeout_sec", File.ReadAllText(path));

        File.AppendAllText(path, "\n[mcp_servers.added-after]\ncommand = \"node\"\n");
        Assert.NotNull(ClientConfigHijacker.Restore(Scan()));
        string restored = File.ReadAllText(path);
        Assert.DoesNotContain("hubris", restored);
        var back = Scan();
        Assert.Equal(["added-after", "github", "my server", "later"], back.Servers.Select(s => s.Name)); // what was added since stays, nothing comes back twice
        Assert.Contains("[mcp_servers.off]\ncommand = \"never\"\nenabled = false\n", restored);                // verbatim, the disabled one too
        Assert.Contains("  \"@modelcontextprotocol/server-github\", # trailing comma is fine\n", restored);
        Assert.False(ClientConfigHijacker.HasRestorePoint(path) && File.Exists(ClientConfigHijacker.SnapshotPathFor(path)));
    }

    [Fact]
    public void Servers_the_codex_app_runs_from_its_own_bundle_are_left_alone()
    {
        // What the ChatGPT desktop app writes into the shared file for its own browser and computer use.
        string own = "[mcp_servers.node_repl]\nargs = []\ncommand = \"/Applications/ChatGPT.app/Contents/Resources/cua_node/bin/node_repl\"\nenv_vars = [\"BROWSER_USE_ACCESS_PIPE_PATH\"]\nstartup_timeout_sec = 120\n\n[mcp_servers.node_repl.env]\nCODEX_HOME = \"/Users/me/.codex\"\n";
        string path = Write(Path.Combine(".codex", "config.toml"), own + "\n[mcp_servers.fs]\ncommand = \"npx\"\nenv_vars = [\"FS_ROOT\"]\n\n[desktop]\nsansFontSize = 14\n");
        var codex = Scan();
        Assert.Equal(["fs"], codex.Servers.Select(s => s.Name)); // not offered for import: behind the gateway it would lose the pipes the app hands it

        ClientConfigHijacker.Hijack(codex, Exe, ["--stdio"]);
        string taken = File.ReadAllText(path);
        Assert.StartsWith(own + "\n[desktop]\nsansFontSize = 14\n\n[mcp_servers.hubris]\n", taken); // still in place, untouched
        Assert.Contains("env_vars = [\"FS_ROOT\"]", taken);                                             // and its variables are not the hub's
        Assert.True(Scan().IsGateway);

        ClientConfigHijacker.Restore(Scan());
        Assert.Equal(["fs"], Scan().Servers.Select(s => s.Name));
        Assert.StartsWith(own, File.ReadAllText(path));
    }

    [Fact]
    public void Install_adds_or_replaces_only_the_hubris_entry()
    {
        string path = Path.Combine(_home, ".codex", "config.toml");
        Assert.True(ClientConfigHijacker.InstallCodex(path, Exe, ["--stdio"])); // no file yet: Codex was never started
        Assert.Equal("[mcp_servers.hubris]\ncommand = \"/Applications/Hubris.app/Contents/MacOS/Hubris\"\nargs = [\"--stdio\"]\n", File.ReadAllText(path));

        File.WriteAllText(path, "model = \"o3\"\n\n[mcp_servers.fs]\ncommand = \"npx\"\n\n[mcp_servers.hubris]\ncommand = \"/old/Hubris\"\nargs = []\nenv_vars = [\"KEEP_ME\"]\ntool_timeout_sec = 900\n\n[mcp_servers.hubris.env]\nHUBRIS_HOME = \"/elsewhere\"\n\n[tui]\ntheme = \"dark\"\n");
        Assert.True(ClientConfigHijacker.InstallCodex(path, Exe, ["--stdio", "--approval-timeout=600"]));
        Assert.Equal("model = \"o3\"\n\n[mcp_servers.fs]\ncommand = \"npx\"\n\n[tui]\ntheme = \"dark\"\n\n[mcp_servers.hubris]\ncommand = \"/Applications/Hubris.app/Contents/MacOS/Hubris\"\nargs = [\"--stdio\", \"--approval-timeout=600\"]\nenv_vars = [\"KEEP_ME\"]\ntool_timeout_sec = 900\n\n[mcp_servers.hubris.env]\n\"HUBRIS_HOME\" = \"/elsewhere\"\n", File.ReadAllText(path)); // what the user gave the hub entry itself is kept
        var codex = Scan();
        Assert.True(codex.HubrisPresent);
        Assert.Equal(["fs"], codex.Servers.Select(s => s.Name));
    }

    [Fact]
    public void A_config_that_cannot_be_edited_safely_is_left_alone()
    {
        // Servers as one value at the top of the file: readable, but there is no table to cut out.
        string inline = "mcp_servers = { fs = { command = \"npx\" } }\n";
        string path = Write(Path.Combine(".codex", "config.toml"), inline);
        var codex = Scan();
        Assert.Equal(["fs"], codex.Servers.Select(s => s.Name));
        Assert.Throws<FormatException>(() => ClientConfigHijacker.Hijack(codex, Exe, ["--stdio"]));
        Assert.False(ClientConfigHijacker.InstallCodex(path, Exe, ["--stdio"]));
        Assert.Equal(inline, File.ReadAllText(path));

        // Not TOML at all: the scan skips it, the install refuses instead of starting from an empty file.
        File.WriteAllText(path, "model = \"unterminated\n[mcp_servers.fs]\n");
        Assert.DoesNotContain(ClientConfigScanner.Scan(workspaceDir: null, home: _home, appData: _home), c => c.Kind == ClientConfigScanner.Codex);
        Assert.False(ClientConfigHijacker.InstallCodex(path, Exe, ["--stdio"]));
        Assert.Equal("model = \"unterminated\n[mcp_servers.fs]\n", File.ReadAllText(path));
    }

    [Fact]
    public void Servers_written_inline_under_the_parent_table_are_read_and_taken_over()
    {
        string path = Write(Path.Combine(".codex", "config.toml"), """
            [mcp_servers]
            fs = { command = "npx", args = ["-y", "server-fs"], env = { ROOT = "/x" } }
            docs.url = "https://docs.test/mcp"

            [history]
            persistence = "none"
            """);
        var codex = Scan();
        Assert.Equal(["fs", "docs"], codex.Servers.Select(s => s.Name));
        Assert.Equal("/x", codex.Servers[0].Env["ROOT"]);
        Assert.Equal("https://docs.test/mcp", codex.Servers[1].Url);

        ClientConfigHijacker.Hijack(codex, Exe, ["--stdio"]);
        Assert.StartsWith("[history]\npersistence = \"none\"\n\n[mcp_servers.hubris]\n", File.ReadAllText(path));
        ClientConfigHijacker.Restore(Scan());
        Assert.Equal(["fs", "docs"], Scan().Servers.Select(s => s.Name));
    }

    [Fact]
    public void Project_config_is_found_and_emptied_when_the_global_one_is_the_gateway()
    {
        string path = Write(Path.Combine("work", "app", ".codex", "config.toml"), "[mcp_servers.local]\ncommand = \"node\"\nargs = [\"srv.js\"]\n");
        var project = Assert.Single(ClientConfigScanner.ScanProjects(Path.Combine(_home, "work")));
        Assert.Equal(ClientConfigScanner.CodexProject, project.Kind);
        Assert.Equal("codex", project.Kind.GlobalKindId);
        Assert.Equal(["local"], project.Servers.Select(s => s.Name));

        ClientConfigHijacker.Hijack(project, Exe, ["--stdio"], empty: true);
        Assert.Equal("[mcp_servers]\n", File.ReadAllText(path));
        var emptied = Assert.Single(ClientConfigScanner.ScanProjects(Path.Combine(_home, "work")));
        Assert.True(emptied.IsGateway);

        ClientConfigHijacker.Restore(emptied);
        Assert.Equal("[mcp_servers.local]\ncommand = \"node\"\nargs = [\"srv.js\"]\n", File.ReadAllText(path));
    }

    [Fact]
    public void Codex_home_variable_moves_the_config_and_the_client_gets_a_readable_name()
    {
        string? before = Environment.GetEnvironmentVariable("CODEX_HOME");
        try
        {
            Environment.SetEnvironmentVariable("CODEX_HOME", Path.Combine(_home, "elsewhere"));
            Assert.Equal(Path.Combine(_home, "elsewhere", "config.toml"), CodexConfig.ConfigPath());
            Assert.Equal(Path.Combine(_home, ".codex", "config.toml"), CodexConfig.ConfigPath(_home)); // a given home (tests) is never redirected
        }
        finally { Environment.SetEnvironmentVariable("CODEX_HOME", before); }

        Assert.Equal("Codex 0.128.0", Hubris.Control.ClientNames.Label("codex-mcp-client 0.128.0"));
    }
}
