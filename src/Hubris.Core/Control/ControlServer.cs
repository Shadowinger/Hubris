using System.Buffers;
using System.IO.Pipelines;
using System.Net.Sockets;
using System.Text.Json;
using Hubris.Transport;

namespace Hubris.Control;

/// <summary>One connected UI client: framed JSON lines over a socket stream with a private write lock.</summary>
public sealed class ControlClient : IAsyncDisposable
{
    private readonly Socket _socket;
    private readonly NetworkStream _stream;
    private readonly PipeReader _reader;
    private readonly JsonLineWriter _writer;
    private int _closed;

    internal ControlClient(Socket socket, int id)
    {
        _socket = socket;
        (PeerPid, PeerPath) = PeerIdentity.Of(socket);
        _stream = new NetworkStream(socket, ownsSocket: true);
        _reader = PipeReader.Create(_stream, new StreamPipeReaderOptions(leaveOpen: true));
        _writer = new JsonLineWriter(PipeWriter.Create(_stream, new StreamPipeWriterOptions(leaveOpen: true)));
        Id = id;
    }

    public int Id { get; }
    /// <summary>Peer process as the kernel reports it; 0 / null where the platform cannot say (Windows).</summary>
    public int PeerPid { get; }
    public string? PeerPath { get; }
    public bool IsClosed => Volatile.Read(ref _closed) == 1;

    /// <summary>Cancellation propagates so a broadcast can give up on a client that stopped reading.</summary>
    public async ValueTask SendAsync(ControlMessage message, CancellationToken ct = default)
    {
        if (IsClosed) return;
        try
        {
            if (!await _writer.WriteAsync(w => JsonSerializer.Serialize(w, message, ControlJsonContext.Default.ControlMessage), ct).ConfigureAwait(false))
                Abort();
        }
        catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException)
        {
            Abort();
        }
    }

    internal async Task ReadLoopAsync(Func<ControlClient, ControlMessage, ValueTask> onMessage, CancellationToken ct)
    {
        try
        {
            await JsonLines.ReadLoopAsync(_reader, async line =>
            {
                ControlMessage? msg = null;
                try
                {
                    var r = new Utf8JsonReader(line, isFinalBlock: true, state: default);
                    msg = JsonSerializer.Deserialize(ref r, ControlJsonContext.Default.ControlMessage);
                }
                catch (JsonException ex)
                {
                    Log.Warn($"control client {Id}: bad frame: {ex.Message}");
                }
                if (msg is not null) await onMessage(this, msg).ConfigureAwait(false);
            }, ct, maxLine: 4 * 1024 * 1024).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException or InvalidDataException)
        {
            Log.Debug($"control client {Id} dropped: {ex.Message}");
        }
        finally
        {
            Volatile.Write(ref _closed, 1);
        }
    }

    /// <summary>Closes the socket so the read loop ends and the server forgets this client.</summary>
    internal void Abort()
    {
        if (Interlocked.Exchange(ref _closed, 1) == 1) return;
        try { _socket.Shutdown(SocketShutdown.Both); } catch (Exception ex) { Log.Debug($"control client {Id} shutdown: {ex.Message}"); }
        try { _socket.Close(); } catch (Exception ex) { Log.Debug($"control client {Id} close: {ex.Message}"); }
    }

    public async ValueTask DisposeAsync()
    {
        Abort();
        await _writer.DisposeAsync().ConfigureAwait(false);
        try { await _reader.CompleteAsync().ConfigureAwait(false); } catch (Exception ex) { Log.Debug($"control client {Id} reader: {ex.Message}"); }
        await _stream.DisposeAsync().ConfigureAwait(false);
    }
}

/// <summary>Unix-domain-socket listener; fans events out to every connected UI and routes their commands back.</summary>
public sealed class ControlServer : IAsyncDisposable
{
    private readonly string _socketPath;
    private readonly Func<ControlClient, ControlMessage, ValueTask> _onCommand;
    private readonly Func<ControlClient, ValueTask>? _onConnected;
    private readonly List<ControlClient> _clients = new();
    private readonly object _gate = new();
    private readonly CancellationTokenSource _lifetime = new();
    private Socket? _listener;
    private Task? _acceptLoop;
    private int _nextId;

    public ControlServer(string socketPath, Func<ControlClient, ControlMessage, ValueTask> onCommand, Func<ControlClient, ValueTask>? onConnected = null)
    {
        _socketPath = socketPath;
        _onCommand = onCommand;
        _onConnected = onConnected;
    }

    public string SocketPath => _socketPath;

    public int ClientCount { get { lock (_gate) return _clients.Count; } }
    public bool HasClients => ClientCount > 0;
    public ControlClient[] Clients { get { lock (_gate) return _clients.ToArray(); } }

    public event Action<int>? ClientCountChanged;

    public void Start()
    {
        string dir = Path.GetDirectoryName(_socketPath)!;
        if (OperatingSystem.IsWindows()) Directory.CreateDirectory(dir);
        else
        {
            // The socket is 0600 only after the chmod below; in a folder nobody else may enter there is no window before it.
            var ownerOnly = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
            Directory.CreateDirectory(dir, ownerOnly);
            try { File.SetUnixFileMode(dir, ownerOnly); } // a folder from an older version; one that is not ours (HUBRIS_RUNTIME_DIR=/tmp) stays as it is
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Log.Debug($"chmod {dir}: {ex.Message}"); }
        }
        if (File.Exists(_socketPath)) File.Delete(_socketPath);

        var listener = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        listener.Bind(new UnixDomainSocketEndPoint(_socketPath));
        listener.Listen(8);
        if (!OperatingSystem.IsWindows())
        {
            try { File.SetUnixFileMode(_socketPath, UnixFileMode.UserRead | UnixFileMode.UserWrite); }
            catch (Exception ex) { Log.Debug($"chmod socket: {ex.Message}"); }
        }
        _listener = listener;
        _acceptLoop = Task.Run(() => AcceptLoopAsync(listener, _lifetime.Token), CancellationToken.None);
        Log.Info($"control socket {_socketPath}");
    }

    private async Task AcceptLoopAsync(Socket listener, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            Socket accepted;
            try { accepted = await listener.AcceptAsync(ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { break; }
            catch (ObjectDisposedException) { break; }
            catch (SocketException ex) { Log.Warn($"control accept: {ex.Message}"); continue; }

            var client = new ControlClient(accepted, Interlocked.Increment(ref _nextId));
            int count;
            lock (_gate) { _clients.Add(client); count = _clients.Count; }
            Log.Info($"control client {client.Id} connected ({count} total) pid={client.PeerPid} exe={client.PeerPath ?? "?"}");
            ClientCountChanged?.Invoke(count);
            _ = Task.Run(() => ServeAsync(client, ct), CancellationToken.None);
        }
    }

    private async Task ServeAsync(ControlClient client, CancellationToken ct)
    {
        try
        {
            if (_onConnected is not null) await _onConnected(client).ConfigureAwait(false);
            await client.ReadLoopAsync(_onCommand, ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Log.Warn($"control client {client.Id} failed: {ex.Message}");
        }
        finally
        {
            int count;
            lock (_gate) { _clients.Remove(client); count = _clients.Count; }
            await client.DisposeAsync().ConfigureAwait(false);
            Log.Info($"control client {client.Id} disconnected ({count} total)");
            ClientCountChanged?.Invoke(count);
        }
    }

    public async ValueTask BroadcastAsync(ControlMessage message)
    {
        ControlClient[] snapshot;
        lock (_gate) { if (_clients.Count == 0) return; snapshot = _clients.ToArray(); }
        foreach (var c in snapshot)
        {
            // A UI that stopped reading must not stall every other client.
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
            cts.CancelAfter(TimeSpan.FromSeconds(2));
            try { await c.SendAsync(message, cts.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) when (!_lifetime.IsCancellationRequested)
            {
                Log.Warn($"control client {c.Id} is not reading; dropping it");
                c.Abort();
            }
        }
    }

    /// <summary>Fire-and-forget broadcast for hot paths; never throws into the caller.</summary>
    public void Broadcast(ControlMessage message)
    {
        if (!HasClients) return;
        _ = Task.Run(async () =>
        {
            try { await BroadcastAsync(message).ConfigureAwait(false); }
            catch (Exception ex) { Log.Debug($"broadcast {message.Type}: {ex.Message}"); }
        }, CancellationToken.None);
    }

    public async ValueTask DisposeAsync()
    {
        _lifetime.Cancel();
        try { _listener?.Dispose(); } catch (Exception ex) { Log.Debug($"listener dispose: {ex.Message}"); }
        if (_acceptLoop is not null) { try { await _acceptLoop.ConfigureAwait(false); } catch (Exception ex) { Log.Debug($"accept loop: {ex.Message}"); } }
        ControlClient[] snapshot;
        lock (_gate) { snapshot = _clients.ToArray(); _clients.Clear(); }
        foreach (var c in snapshot) await c.DisposeAsync().ConfigureAwait(false);
        try { if (File.Exists(_socketPath)) File.Delete(_socketPath); } catch (Exception ex) { Log.Debug($"unlink socket: {ex.Message}"); }
        _lifetime.Dispose();
    }
}
