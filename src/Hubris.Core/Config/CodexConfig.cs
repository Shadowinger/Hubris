using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using Hubris.Transport;

namespace Hubris.Config;

/// <summary>
/// Codex (CLI, desktop app and IDE extension share it) keeps its MCP servers as <c>[mcp_servers.&lt;name&gt;]</c> tables in
/// <c>~/.codex/config.toml</c>. This reads them and rewrites only those tables: every other byte of the file stays.
/// </summary>
public static class CodexConfig
{
    public const string RootKey = "mcp_servers";

    public static bool IsCodex(ClientKind kind) => kind.RootKey == RootKey;

    /// <summary><c>$CODEX_HOME/config.toml</c>, else <c>~/.codex/config.toml</c>. A given <paramref name="home"/> (tests) ignores the variable.</summary>
    public static string ConfigPath(string? home = null)
    {
        if (home is null && Environment.GetEnvironmentVariable("CODEX_HOME") is { Length: > 0 } codexHome) return Path.Combine(codexHome, "config.toml");
        return Path.Combine(home ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".codex", "config.toml");
    }

    // ---------------------------------------------------------------- reading

    /// <summary>The servers in the shape the other clients use (command/args/env or url/headers), and whether the file has an MCP table at all.</summary>
    /// <exception cref="FormatException">The file is not valid TOML.</exception>
    public static JsonObject ReadServers(string text, out bool hasTable)
    {
        var (tables, servers) = Read(text);
        hasTable = tables.Exists(IsMcp) || tables[0].Values.ContainsKey(RootKey);
        var result = new JsonObject();
        foreach (var kv in servers)
        {
            if (kv.Value is not JsonObject entry) continue;
            if (entry["enabled"] is JsonValue on && on.TryGetValue<bool>(out bool enabled) && !enabled) continue; // importing it would switch it on
            if (IsAppOwned(entry)) continue;
            var o = new JsonObject();
            foreach (string key in (string[])["command", "args", "env", "url"])
                if (entry[key] is { } node) o[key] = node.DeepClone();

            // Codex names the variable a secret comes from; a bridge says the same with ${NAME}, so no secret is copied.
            var headers = entry["http_headers"] is JsonObject h ? (JsonObject)h.DeepClone() : new JsonObject();
            if (entry["env_http_headers"] is JsonObject eh)
                foreach (var e in eh)
                    if (Str(e.Value) is { } name) headers[e.Key] = "${" + name + "}";
            if (Str(entry["bearer_token_env_var"]) is { Length: > 0 } bearer) headers["Authorization"] = "Bearer ${" + bearer + "}";
            if (headers.Count > 0) o["headers"] = headers;

            foreach (string key in (string[])["cwd", "http_headers_helper"])
                if (entry.ContainsKey(key)) Log.Warn($"Codex server '{kv.Key}': '{key}' has no equivalent in a Hubris bridge and is not carried over");
            result[kv.Key] = o;
        }
        return result;
    }

    // ---------------------------------------------------------------- rewriting

    /// <summary>
    /// Takes every MCP table out of <paramref name="text"/> and appends one Hubris entry (or a bare <c>[mcp_servers]</c>
    /// when <paramref name="empty"/>). <c>Removed</c> is what was taken out, verbatim, for <see cref="Restore"/>.
    /// </summary>
    /// <exception cref="FormatException">Not valid TOML, or the servers are written in a form that cannot be cut out safely.</exception>
    public static (string Text, string Removed) Takeover(string text, string exePath, IReadOnlyList<string> serverArgs, bool empty = false)
    {
        var (tables, servers) = Read(text);
        RefuseRootValue(tables);
        var (kept, removed) = Cut(text, tables, t => IsMcp(t) && !(t.Path.Count > 1 && servers[t.Path[1]] is JsonObject entry && IsAppOwned(entry)));
        return (Append(kept, empty ? "[" + RootKey + "]\n" : HubrisEntry(exePath, serverArgs, servers)), removed);
    }

    /// <summary>Puts <paramref name="removed"/> back in place of the Hubris entry; servers added since the takeover stay.</summary>
    public static string Restore(string text, string removed)
    {
        var (tables, servers) = Read(text);
        var (savedTables, saved) = Read(removed);
        bool savedParent = savedTables.Exists(t => IsMcp(t) && t.Path.Count == 1);
        var (kept, _) = Cut(text, tables, t => IsMcp(t) && (t.Path.Count == 1
            ? savedParent || t.Values.Count == 0 // two [mcp_servers] tables would be invalid; the bare one is our "emptied" marker
            : saved.ContainsKey(t.Path[1]) || IsHubris(servers, t.Path[1])));
        return Append(kept, removed);
    }

    /// <summary>Adds or replaces only the Hubris entry (--install-codex).</summary>
    public static string Install(string text, string exePath, IReadOnlyList<string> serverArgs)
    {
        var (tables, servers) = Read(text);
        RefuseRootValue(tables);
        foreach (var t in tables)
            if (IsMcp(t) && t.Path.Count == 1 && t.Values.ContainsKey(ClientConfigHijacker.ServerKey))
                throw new FormatException($"'{ClientConfigHijacker.ServerKey}' is written inline under [{RootKey}]; remove that line first");
        var (kept, _) = Cut(text, tables, t => IsMcp(t) && t.Path.Count > 1 && IsHubris(servers, t.Path[1]));
        return Append(kept, HubrisEntry(exePath, serverArgs, servers, hubrisOnly: true));
    }

    /// <summary>The server tables of <paramref name="added"/> that <paramref name="existing"/> does not hold yet (a later takeover only adds to the first snapshot).</summary>
    public static string NewTables(string existing, string added)
    {
        var (_, have) = Read(existing);
        var (tables, servers) = Read(added);
        // shortcut: servers written inline under a bare [mcp_servers] after the first takeover are not merged, upgrade if Codex ever writes that form itself
        return Cut(added, tables, t => IsMcp(t) && t.Path.Count > 1 && !have.ContainsKey(t.Path[1]) && !IsHubris(servers, t.Path[1])).Removed;
    }

    private static bool IsMcp(Table t) => t.Path.Count > 0 && t.Path[0] == RootKey;

    /// <summary>
    /// A server the Codex desktop app runs from inside its own bundle (node_repl, behind its browser and computer use). The app
    /// writes the entry itself and feeds it pipes and variables at run time; behind the gateway it would lose them, so it is
    /// neither imported nor cut out.
    /// </summary>
    private static bool IsAppOwned(JsonObject entry)
        => Str(entry["command"]) is { } command && AppBundles.Any(b => command.Contains(b, StringComparison.OrdinalIgnoreCase));

    private static readonly string[] AppBundles = ["/ChatGPT.app/", "/Codex.app/", "\\OpenAI.Codex_"]; // macOS now and before; the Windows package folder

    private static bool IsHubris(JsonObject servers, string name) => servers[name] is JsonObject entry && ClientConfigScanner.IsHubrisEntry(name, entry);

    private static void RefuseRootValue(List<Table> tables)
    {
        if (tables[0].Values.ContainsKey(RootKey))
            throw new FormatException($"{RootKey} is written as a value at the top of the file; write the servers as [{RootKey}.<name>] tables first");
    }

    private static (string Kept, string Removed) Cut(string text, List<Table> tables, Predicate<Table> remove)
    {
        var kept = new StringBuilder();
        var removed = new StringBuilder();
        int pos = 0;
        foreach (var t in tables)
        {
            if (t.Path.Count == 0 || !remove(t)) continue;
            int end = t.End;
            // The blank lines after a table go with it, or every takeover would leave a taller gap behind.
            while (end < text.Length)
            {
                int eol = text.IndexOf('\n', end);
                int next = eol < 0 ? text.Length : eol + 1;
                if (!text.AsSpan(end, next - end).IsWhiteSpace()) break;
                end = next;
            }
            kept.Append(text, pos, t.Start - pos);
            removed.Append(text, t.Start, end - t.Start);
            if (removed.Length > 0 && removed[^1] != '\n') removed.Append('\n');
            pos = end;
        }
        kept.Append(text, pos, text.Length - pos);
        return (kept.ToString(), removed.ToString());
    }

    private static string Append(string text, string block)
    {
        block = block.TrimEnd();
        if (block.Length == 0) return text;
        string head = text.TrimEnd();
        return (head.Length == 0 ? block : head + "\n\n" + block) + "\n";
    }

    private static string HubrisEntry(string exePath, IReadOnlyList<string> serverArgs, JsonObject servers, bool hubrisOnly = false)
    {
        // Codex hands a server only the variables it is told to; the bridges now start from the hub, so the hub must receive theirs.
        var vars = new SortedSet<string>(StringComparer.Ordinal);
        double toolTimeout = 0;
        JsonObject? ownEnv = null;
        foreach (var kv in servers)
        {
            if (kv.Value is not JsonObject entry) continue;
            bool own = ClientConfigScanner.IsHubrisEntry(kv.Key, entry);
            if (own && entry["env"] is JsonObject given) ownEnv = given; // what the user gave the hub itself (HUBRIS_HOME, a proxy) outlives a re-install
            // Only a limit the user put on the hub entry is kept. Codex enforces tool_timeout_sec to the second and has no such limit
            // without it (0.174: a 240 s call passes), so writing one here would cut off calls that work today.
            if (own && entry["tool_timeout_sec"] is JsonValue tv) toolTimeout = tv.TryGetValue<long>(out long whole) ? whole : tv.TryGetValue<double>(out double secs) ? secs : 0;
            if (hubrisOnly && !own || IsAppOwned(entry)) continue;
            if (entry["env_vars"] is JsonArray list)
                foreach (var v in list)
                    if ((Str(v) ?? Str((v as JsonObject)?["name"])) is { Length: > 0 } name) vars.Add(name);
            if (Str(entry["bearer_token_env_var"]) is { Length: > 0 } bearer) vars.Add(bearer);
            if (entry["env_http_headers"] is JsonObject eh)
                foreach (var e in eh)
                    if (Str(e.Value) is { Length: > 0 } name) vars.Add(name);
        }

        var sb = new StringBuilder();
        sb.Append('[').Append(RootKey).Append('.').Append(ClientConfigHijacker.ServerKey).Append("]\n");
        sb.Append("command = ").Append(Quote(exePath)).Append('\n');
        sb.Append("args = [").AppendJoin(", ", serverArgs.Select(Quote)).Append("]\n");
        if (vars.Count > 0) sb.Append("env_vars = [").AppendJoin(", ", vars.Select(Quote)).Append("]\n");
        if (toolTimeout > 0) sb.Append("tool_timeout_sec = ").Append(Math.Ceiling(toolTimeout).ToString(CultureInfo.InvariantCulture)).Append('\n');
        if (ownEnv is { Count: > 0 })
        {
            sb.Append("\n[").Append(RootKey).Append('.').Append(ClientConfigHijacker.ServerKey).Append(".env]\n");
            foreach (var kv in ownEnv)
                if (Str(kv.Value) is { } value) sb.Append(Quote(kv.Key)).Append(" = ").Append(Quote(value)).Append('\n');
        }
        return sb.ToString();
    }

    private static string Quote(string s)
    {
        var sb = new StringBuilder(s.Length + 2).Append('"');
        foreach (char c in s)
        {
            if (c is '"' or '\\') sb.Append('\\').Append(c);
            else if (c < ' ' || c == '\u007f') sb.Append("\\u").Append(((int)c).ToString("X4", CultureInfo.InvariantCulture));
            else sb.Append(c);
        }
        return sb.Append('"').ToString();
    }

    private static string? Str(JsonNode? node) => node is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

    // ---------------------------------------------------------------- TOML

    /// <summary>One table: its key path, the offset its header line starts at, the offset its last line ends at, and its values.</summary>
    private sealed class Table
    {
        public List<string> Path = new();
        public int Start, End;
        public JsonObject Values = new();
    }

    /// <summary>Every table in file order (the first is the headerless top of the file) and the merged <c>mcp_servers</c> tree.</summary>
    private static (List<Table> Tables, JsonObject Servers) Read(string text)
    {
        var tables = new TomlReader(text).ReadDocument();
        var servers = new JsonObject();
        if (tables[0].Values[RootKey] is JsonObject top) Merge(servers, top);
        foreach (var t in tables)
        {
            if (!IsMcp(t)) continue;
            var target = servers;
            foreach (string key in t.Path.Skip(1))
            {
                if (target[key] is not JsonObject child) { child = new JsonObject(); target[key] = child; }
                target = child;
            }
            Merge(target, t.Values);
        }
        return (tables, servers);
    }

    private static void Merge(JsonObject target, JsonObject source)
    {
        foreach (var kv in source)
        {
            if (kv.Value is JsonObject child && target[kv.Key] is JsonObject existing) Merge(existing, child);
            else target[kv.Key] = kv.Value?.DeepClone();
        }
    }

    /// <summary>As much TOML as a config file uses: tables, dotted and quoted keys, the four string forms, arrays, inline tables, bare scalars.</summary>
    private sealed class TomlReader(string text)
    {
        private int _i;

        public List<Table> ReadDocument()
        {
            var tables = new List<Table> { new() };
            var current = tables[0];
            while (true)
            {
                SkipBlank(newlines: true);
                if (_i >= text.Length) break;
                if (text[_i] == '[')
                {
                    int start = text.LastIndexOf('\n', _i) + 1;
                    bool array = _i + 1 < text.Length && text[_i + 1] == '[';
                    _i += array ? 2 : 1;
                    var path = ReadKeyPath();
                    Expect(']');
                    if (array) Expect(']');
                    EndLine();
                    current = new Table { Path = path, Start = start, End = _i };
                    tables.Add(current);
                    continue;
                }
                var keys = ReadKeyPath();
                Expect('=');
                SkipBlank(newlines: false);
                var value = ReadValue();
                EndLine();
                Set(current.Values, keys, value);
                current.End = _i;
            }
            return tables;
        }

        private FormatException Error(string what)
        {
            int line = 1;
            for (int k = 0; k < _i && k < text.Length; k++) if (text[k] == '\n') line++;
            return new FormatException($"line {line}: {what}");
        }

        private void SkipBlank(bool newlines)
        {
            while (_i < text.Length)
            {
                char c = text[_i];
                if (c is ' ' or '\t' || newlines && c is '\r' or '\n') _i++;
                else if (c == '#') { while (_i < text.Length && text[_i] != '\n') _i++; if (!newlines) return; }
                else return;
            }
        }

        private void Expect(char c)
        {
            SkipBlank(newlines: false);
            if (_i >= text.Length || text[_i] != c) throw Error($"expected '{c}'");
            _i++;
        }

        /// <summary>Only blanks and a comment may follow on the line; consumes the line break.</summary>
        private void EndLine()
        {
            SkipBlank(newlines: false);
            if (_i < text.Length && text[_i] == '\r') _i++;
            if (_i >= text.Length) return;
            if (text[_i] != '\n') throw Error($"unexpected '{text[_i]}'");
            _i++;
        }

        private List<string> ReadKeyPath()
        {
            var path = new List<string>();
            while (true)
            {
                SkipBlank(newlines: false);
                if (_i >= text.Length) throw Error("expected a key");
                char c = text[_i];
                if (c is '"' or '\'') path.Add(ReadString());
                else
                {
                    int start = _i;
                    while (_i < text.Length && (char.IsAsciiLetterOrDigit(text[_i]) || text[_i] is '_' or '-')) _i++;
                    if (_i == start) throw Error($"unexpected '{c}' in a key");
                    path.Add(text[start.._i]);
                }
                SkipBlank(newlines: false);
                if (_i < text.Length && text[_i] == '.') { _i++; continue; }
                return path;
            }
        }

        private static void Set(JsonObject target, List<string> keys, JsonNode? value)
        {
            for (int k = 0; k < keys.Count - 1; k++)
            {
                if (target[keys[k]] is not JsonObject child) { child = new JsonObject(); target[keys[k]] = child; }
                target = child;
            }
            target[keys[^1]] = value;
        }

        private JsonNode? ReadValue()
        {
            if (_i >= text.Length) throw Error("expected a value");
            char c = text[_i];
            if (c is '"' or '\'') return JsonValue.Create(ReadString());
            if (c == '[')
            {
                _i++;
                var arr = new JsonArray();
                while (true)
                {
                    SkipBlank(newlines: true);
                    if (_i >= text.Length) throw Error("unterminated array");
                    if (text[_i] == ']') { _i++; return arr; }
                    arr.Add(ReadValue());
                    SkipBlank(newlines: true);
                    if (_i < text.Length && text[_i] == ',') _i++;
                    else if (_i >= text.Length || text[_i] != ']') throw Error("expected ',' or ']'");
                }
            }
            if (c == '{')
            {
                _i++;
                var obj = new JsonObject();
                while (true)
                {
                    SkipBlank(newlines: true); // TOML 1.1 lets an inline table span lines
                    if (_i >= text.Length) throw Error("unterminated inline table");
                    if (text[_i] == '}') { _i++; return obj; }
                    var keys = ReadKeyPath();
                    Expect('=');
                    SkipBlank(newlines: false);
                    Set(obj, keys, ReadValue());
                    SkipBlank(newlines: true);
                    if (_i < text.Length && text[_i] == ',') _i++;
                    else if (_i >= text.Length || text[_i] != '}') throw Error("expected ',' or '}'");
                }
            }
            int start = _i;
            while (_i < text.Length && text[_i] is not (',' or ']' or '}' or '#' or '\n' or '\r')) _i++;
            string raw = text[start.._i].Trim();
            if (raw.Length == 0) throw Error("expected a value");
            if (raw == "true") return JsonValue.Create(true);
            if (raw == "false") return JsonValue.Create(false);
            string digits = raw.Replace("_", string.Empty);
            if (long.TryParse(digits, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out long n)) return JsonValue.Create(n);
            if (double.TryParse(digits, NumberStyles.Float, CultureInfo.InvariantCulture, out double d) && double.IsFinite(d)) return JsonValue.Create(d);
            return JsonValue.Create(raw); // a date, inf, a hex number: nothing a server entry is read for
        }

        private string ReadString()
        {
            char q = text[_i];
            bool multi = _i + 2 < text.Length && text[_i + 1] == q && text[_i + 2] == q;
            _i += multi ? 3 : 1;
            if (multi)
            {
                if (_i < text.Length && text[_i] == '\r') _i++;
                if (_i < text.Length && text[_i] == '\n') _i++; // a line break right after the opening quotes is not part of the string
            }
            var sb = new StringBuilder();
            while (true)
            {
                if (_i >= text.Length) throw Error("unterminated string");
                char c = text[_i];
                if (c == q)
                {
                    if (!multi) { _i++; return sb.ToString(); }
                    if (_i + 2 < text.Length && text[_i + 1] == q && text[_i + 2] == q)
                    {
                        _i += 3;
                        while (_i < text.Length && text[_i] == q) { sb.Append(q); _i++; } // up to two quotes may sit right before the closing three
                        return sb.ToString();
                    }
                    sb.Append(c); _i++;
                    continue;
                }
                if (c == '\n' && !multi) throw Error("unterminated string");
                if (c != '\\' || q == '\'') { sb.Append(c); _i++; continue; }

                if (++_i >= text.Length) throw Error("unterminated string");
                char e = text[_i++];
                switch (e)
                {
                    case 'b': sb.Append('\b'); break;
                    case 't': sb.Append('\t'); break;
                    case 'n': sb.Append('\n'); break;
                    case 'f': sb.Append('\f'); break;
                    case 'r': sb.Append('\r'); break;
                    case 'e': sb.Append('\u001b'); break;
                    case '"' or '\\': sb.Append(e); break;
                    case 'x' or 'u' or 'U':
                        int len = e == 'x' ? 2 : e == 'u' ? 4 : 8;
                        if (_i + len > text.Length || !int.TryParse(text.AsSpan(_i, len), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out int code) || code > 0x10FFFF || code is >= 0xD800 and <= 0xDFFF)
                            throw Error("invalid escape in a string");
                        sb.Append(char.ConvertFromUtf32(code));
                        _i += len;
                        break;
                    default:
                        // A backslash at the end of a line joins it with the next one, without the whitespace between.
                        if (!multi || e is not (' ' or '\t' or '\r' or '\n')) throw Error($"invalid escape '\\{e}'");
                        while (_i < text.Length && char.IsWhiteSpace(text[_i])) _i++;
                        break;
                }
            }
        }
    }
}
