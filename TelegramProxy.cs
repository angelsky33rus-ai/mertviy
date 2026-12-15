using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Net.Security;
using System.Security.Cryptography;
using System.Text;

namespace Mertviy;

/// <summary>
/// AES-256-CTR keystream cipher used by MTProto obfuscation.
/// The counter block is the 128-bit big-endian integer formed by the IV,
/// incremented once per 16-byte block. Encryption and decryption are the
/// same operation (XOR with the keystream).
/// </summary>
internal sealed class AesCtr : IDisposable
{
    private readonly System.Security.Cryptography.Aes _aes = System.Security.Cryptography.Aes.Create();
    private readonly ICryptoTransform _ecb;
    private readonly byte[] _counter;
    private readonly byte[] _block = new byte[16];
    private int _pos = 16;

    public AesCtr(byte[] key, byte[] iv)
    {
        if (key.Length != 32) throw new ArgumentException("AES-256 key must be 32 bytes.", nameof(key));
        if (iv.Length != 16) throw new ArgumentException("IV must be 16 bytes.", nameof(iv));
        _aes.Mode = CipherMode.ECB;
        _aes.Padding = PaddingMode.None;
        _aes.Key = key;
        _ecb = _aes.CreateEncryptor();
        _counter = (byte[])iv.Clone();
    }

    public void Transform(byte[] buffer, int offset, int count)
    {
        for (var i = 0; i < count; i++)
        {
            if (_pos == 16)
            {
                var written = 0;
                while (written < 16)
                    written += _ecb.TransformBlock(_counter, written, 16 - written, _block, written);
                IncrementCounter();
                _pos = 0;
            }
            buffer[offset + i] ^= _block[_pos++];
        }
    }

    public void FastForward(long bytes)
    {
        var chunk = new byte[(int)Math.Min(bytes, 65536)];
        while (bytes > 0)
        {
            var take = (int)Math.Min(chunk.Length, bytes);
            Transform(chunk, 0, take);
            bytes -= take;
        }
    }

    private void IncrementCounter()
    {
        for (var i = _counter.Length - 1; i >= 0; i--)
        {
            if (++_counter[i] != 0) break;
        }
    }

    public void Dispose()
    {
        _ecb.Dispose();
        _aes.Dispose();
    }
}

/// <summary>
/// Minimal WebSocket client (RFC 6455) over a TLS stream for the Telegram
/// MTProto WebSocket endpoint: binary frames, client-to-server frames masked,
/// fragmentation reassembly, ping/pong handling. Connects directly to a data
/// center IP while presenting the kws*.web.telegram.org SNI/Host name.
/// </summary>
internal sealed class TelegramWsConn : IDisposable
{
    private const int MaxMessageLength = 16 * 1024 * 1024;
    private const string WsPath = "/apiws";
    private static readonly byte[] EmptyMask = new byte[4];

    private readonly TcpClient _tcp;
    private readonly Stream _stream;
    private readonly Queue<byte> _pending = new();
    private readonly MemoryStream _fragment = new();
    private readonly byte[] _oneByte = new byte[1];
    private bool _disposed;

    private TelegramWsConn(TcpClient tcp, Stream stream, IEnumerable<byte> pending)
    {
        _tcp = tcp;
        _stream = stream;
        foreach (var b in pending) _pending.Enqueue(b);
    }

    public static async Task<TelegramWsConn> ConnectAsync(string targetIp, string domain, bool isTestDc, CancellationToken cancellationToken)
    {
        var tcp = new TcpClient { NoDelay = true };
        try
        {
            await tcp.ConnectAsync(targetIp, 443, cancellationToken);
            var ssl = new SslStream(tcp.GetStream(), leaveInnerStreamOpen: false);
            await ssl.AuthenticateAsClientAsync(new SslClientAuthenticationOptions { TargetHost = domain }, cancellationToken);

            var key = Convert.ToBase64String(RandomNumberGenerator.GetBytes(16));
            var path = isTestDc ? WsPath + "_test" : WsPath;
            var request = string.Create(System.Globalization.CultureInfo.InvariantCulture,
                $"GET {path} HTTP/1.1\r\nHost: {domain}\r\nUpgrade: websocket\r\nConnection: Upgrade\r\n" +
                $"Sec-WebSocket-Key: {key}\r\nSec-WebSocket-Version: 13\r\nSec-WebSocket-Protocol: binary\r\n\r\n");
            await ssl.WriteAsync(Encoding.ASCII.GetBytes(request), cancellationToken);

            var header = new List<byte>(512);
            var buffer = new byte[512];
            while (true)
            {
                var read = await ssl.ReadAsync(buffer, cancellationToken);
                if (read == 0) throw new IOException("WebSocket handshake: connection closed by remote host.");
                for (var i = 0; i < read; i++) header.Add(buffer[i]);
                if (header.Count > 65536) throw new IOException("WebSocket handshake: response too large.");
                if (EndOfHeaders(header)) break;
            }

            var separator = IndexOfDoubleCrLf(header);
            var statusLine = Encoding.ASCII.GetString(header.GetRange(0, separator).ToArray());
            var parts = statusLine.Split(' ', 3);
            if (parts.Length < 2 || !int.TryParse(parts[1], out var status) || status != 101)
                throw new IOException($"WebSocket upgrade rejected: {statusLine}");

            var remainder = header.GetRange(separator + 4, header.Count - separator - 4);
            return new TelegramWsConn(tcp, ssl, remainder);
        }
        catch
        {
            tcp.Dispose();
            throw;
        }
    }

    public async Task SendAsync(byte[] data, CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var mask = RandomNumberGenerator.GetBytes(4);
        var length = data.Length;
        var headerLength = length < 126 ? 2 : length <= 0xFFFF ? 4 : 10;
        var frame = new byte[headerLength + 4 + length];
        frame[0] = 0x82; // FIN + binary opcode
        if (length < 126)
        {
            frame[1] = (byte)(0x80 | length);
        }
        else if (length <= 0xFFFF)
        {
            frame[1] = (byte)(0x80 | 126);
            frame[2] = (byte)(length >> 8);
            frame[3] = (byte)length;
        }
        else
        {
            frame[1] = (byte)(0x80 | 127);
            for (var i = 0; i < 8; i++) frame[2 + i] = (byte)(length >> (56 - 8 * i));
        }
        frame[headerLength] = mask[0];
        frame[headerLength + 1] = mask[1];
        frame[headerLength + 2] = mask[2];
        frame[headerLength + 3] = mask[3];
        for (var i = 0; i < length; i++) frame[headerLength + 4 + i] = (byte)(data[i] ^ mask[i & 3]);
        await _stream.WriteAsync(frame, cancellationToken);
    }

    /// <summary>Returns the next complete data message, or null when the peer closed the connection.</summary>
    public async Task<byte[]?> ReceiveAsync(CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        while (true)
        {
            var b0 = await ReadByteAsync(cancellationToken);
            var b1 = await ReadByteAsync(cancellationToken);
            var fin = (b0 & 0x80) != 0;
            var opcode = b0 & 0x0F;
            var masked = (b1 & 0x80) != 0;
            var length = (long)(b1 & 0x7F);
            if (length == 126) length = await ReadLengthAsync(2, cancellationToken);
            else if (length == 127) length = await ReadLengthAsync(8, cancellationToken);
            if (length > MaxMessageLength) throw new IOException($"WebSocket frame too large: {length} bytes.");
            var maskKey = masked ? await ReadExactAsync(4, cancellationToken) : EmptyMask;
            var payload = await ReadExactAsync((int)length, cancellationToken);
            if (masked)
                for (var i = 0; i < payload.Length; i++) payload[i] ^= maskKey[i & 3];

            switch (opcode)
            {
                case 0x8: // close
                    _ = TrySendFrameAsync(0x8, payload.Length >= 2 ? payload.AsSpan(0, 2).ToArray() : Array.Empty<byte>());
                    return null;
                case 0x9: // ping
                    _ = TrySendFrameAsync(0xA, payload);
                    break;
                case 0xA: // pong
                    break;
                case 0x0: // continuation
                case 0x1: // text
                case 0x2: // binary
                    _fragment.Write(payload);
                    if (fin)
                    {
                        var message = _fragment.ToArray();
                        _fragment.SetLength(0);
                        return message;
                    }
                    break;
                default:
                    throw new IOException($"Unexpected WebSocket opcode: {opcode}.");
            }
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _stream.Dispose();
        _tcp.Dispose();
    }

    private async Task<TelegramWsConn?> TrySendFrameAsync(int opcode, byte[] payload)
    {
        try
        {
            var mask = RandomNumberGenerator.GetBytes(4);
            var frame = new byte[2 + 4 + payload.Length];
            frame[0] = (byte)(0x80 | opcode);
            frame[1] = (byte)(0x80 | payload.Length);
            mask.CopyTo(frame, 2);
            for (var i = 0; i < payload.Length; i++) frame[6 + i] = (byte)(payload[i] ^ mask[i & 3]);
            await _stream.WriteAsync(frame);
        }
        catch { /* keep-alive frames are best effort */ }
        return null;
    }

    private async Task<byte> ReadByteAsync(CancellationToken cancellationToken)
    {
        if (_pending.Count > 0) return _pending.Dequeue();
        var read = await _stream.ReadAsync(_oneByte, cancellationToken);
        if (read == 0) throw new EndOfStreamException("WebSocket connection closed.");
        return _oneByte[0];
    }

    private async Task<byte[]> ReadExactAsync(int count, CancellationToken cancellationToken)
    {
        var buffer = new byte[count];
        var offset = 0;
        while (offset < count)
        {
            if (_pending.Count > 0)
            {
                while (offset < count && _pending.Count > 0) buffer[offset++] = _pending.Dequeue();
                continue;
            }
            var read = await _stream.ReadAsync(buffer.AsMemory(offset), cancellationToken);
            if (read == 0) throw new EndOfStreamException("WebSocket connection closed.");
            offset += read;
        }
        return buffer;
    }

    private async Task<long> ReadLengthAsync(int bytes, CancellationToken cancellationToken)
    {
        long value = 0;
        for (var i = 0; i < bytes; i++) value = (value << 8) | await ReadByteAsync(cancellationToken);
        return value;
    }

    private static bool EndOfHeaders(List<byte> header)
    {
        return header.Count >= 4 &&
            header[header.Count - 4] == 13 && header[header.Count - 3] == 10 &&
            header[header.Count - 2] == 13 && header[header.Count - 1] == 10;
    }

    private static int IndexOfDoubleCrLf(List<byte> header)
    {
        for (var i = 0; i + 3 < header.Count; i++)
        {
            if (header[i] == 13 && header[i + 1] == 10 && header[i + 2] == 13 && header[i + 3] == 10) return i;
        }
        throw new IOException("WebSocket handshake: malformed response.");
    }
}

/// <summary>
/// Built-in MTProto WebSocket proxy for Telegram Desktop, a C# reimplementation
/// of the core of Flowseal tg-ws-proxy (MIT License). Listens on a local TCP
/// port, accepts MTProto obfuscated connections (dd-secret), extracts the
/// target data center from the init-2 packet, and relays the session either
/// through a WebSocket to kws*.web.telegram.org (riding allowed HTTPS traffic)
/// or through a direct TCP connection to the data center IP as a fallback.
/// Telegram adds the proxy automatically when the tg://proxy link is opened,
/// so no manual proxy settings are required inside Telegram.
/// </summary>
internal sealed class TelegramWsProxy : IDisposable
{
    private const int HandshakeLength = 64;
    private const int SkipLength = 8;
    private const int PrekeyLength = 32;
    private const int IvLength = 16;
    private const int ProtoTagPosition = 56;
    private const int DcIndexPosition = 60;
    private const int PoolSize = 4;
    private const double PoolMaxAgeSeconds = 120;
    private const string UniversalWsTargetIp = "149.154.167.220";

    private static readonly byte[] ProtoTagAbridged = { 0xEF, 0xEF, 0xEF, 0xEF };
    private static readonly byte[] ProtoTagIntermediate = { 0xEE, 0xEE, 0xEE, 0xEE };
    private static readonly byte[] ProtoTagSecure = { 0xDD, 0xDD, 0xDD, 0xDD };
    private static readonly byte[][] ReservedStarts =
    {
        Encoding.ASCII.GetBytes("HEAD"), Encoding.ASCII.GetBytes("POST"), Encoding.ASCII.GetBytes("GET "),
        ProtoTagIntermediate, ProtoTagSecure, new byte[] { 0x16, 0x03, 0x01, 0x02 }, Encoding.ASCII.GetBytes("OPTI")
    };
    private const byte ReservedFirstByte = 0xEF;

    private static readonly Dictionary<int, string> DcDefaultIps = new()
    {
        [1] = "149.154.175.50", [2] = "149.154.167.51", [3] = "149.154.175.100",
        [4] = "149.154.167.91", [5] = "149.154.171.5", [203] = "91.105.192.100"
    };
    private static readonly Dictionary<int, string> DcTestIps = new()
    {
        [1] = "149.154.175.10", [2] = "149.154.167.40", [3] = "149.154.175.117"
    };

    private readonly string _host;
    private readonly byte[] _secret;
    private readonly Action<string>? _log;
    private CancellationTokenSource? _cts;
    private TcpListener? _listener;
    private readonly ConcurrentDictionary<PoolKey, ConcurrentBag<PooledConnection>> _pool = new();
    private readonly ConcurrentDictionary<PoolKey, byte> _refilling = new();
    private readonly ConcurrentDictionary<PoolKey, DateTime> _refillAfter = new();
    private readonly ConcurrentDictionary<PoolKey, int> _refillFailures = new();
    private int _connectionsServed;

    public TelegramWsProxy(string host, int port, byte[] secret, Action<string>? log = null)
    {
        _host = host;
        Port = port;
        _secret = secret;
        _log = log;
        SecretHex = Convert.ToHexString(secret).ToLowerInvariant();
        // Telegram Desktop accepts a 17-byte secret whose first byte is 0xDD
        // for obfuscated2 connections; the crypto secret is the remaining 16
        // bytes (same convention as Flowseal tg-ws-proxy).
        ProxyLink = $"tg://proxy?server={host}&port={port}&secret=dd{SecretHex}";
    }

    public int Port { get; }
    public string SecretHex { get; }
    public string ProxyLink { get; }
    public bool IsRunning => _listener is not null;

    public void Start()
    {
        if (IsRunning) return;
        _cts = new CancellationTokenSource();
        var listener = new TcpListener(IPAddress.Parse(_host), Port);
        listener.Start();
        _listener = listener;
        _ = Task.Run(() => AcceptLoopAsync(listener, _cts.Token));
        _log?.Invoke($"Telegram WS-прокси запущен на {_host}:{Port}. Нажмите «Подключить Telegram», чтобы добавить его в Telegram.");
    }

    public void Stop()
    {
        var cts = _cts;
        var listener = _listener;
        _cts = null;
        _listener = null;
        try { listener?.Stop(); } catch { /* already stopped */ }
        cts?.Cancel();
        cts?.Dispose();
        foreach (var (_, bag) in _pool)
            foreach (var item in bag)
                item.Connection.Dispose();
        _pool.Clear();
        _refilling.Clear();
        _refillAfter.Clear();
        _refillFailures.Clear();
    }

    public void Dispose() => Stop();

    private async Task AcceptLoopAsync(TcpListener listener, CancellationToken cancellationToken)
    {
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                var client = await listener.AcceptTcpClientAsync(cancellationToken);
                _ = Task.Run(() => HandleClientAsync(client, cancellationToken));
            }
        }
        catch (OperationCanceledException) { }
        catch (ObjectDisposedException) { }
        catch (SocketException) { }
    }

    private async Task HandleClientAsync(TcpClient client, CancellationToken cancellationToken)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        try
        {
            client.NoDelay = true;
            var stream = client.GetStream();
            var handshake = new byte[HandshakeLength];
            if (!await ReadExactAsync(stream, handshake, linked.Token)) return;
            if (!TryParseHandshake(handshake, _secret, out var dc, out var isMedia, out var protoTag, out var prekeyAndIv))
            {
                _log?.Invoke("Telegram: получен неверный MTProto handshake (неверный ключ прокси?).");
                return;
            }

            var isTestDc = false;
            if (dc >= 10000) { dc -= 10000; isTestDc = true; }
            var dcIndex = (short)(isMedia ? -dc : dc);
            var relayInit = GenerateRelayInit(protoTag, dcIndex);
            using var crypto = BuildCryptoContext(prekeyAndIv, relayInit);
            Interlocked.Increment(ref _connectionsServed);

            var domain = WsDomain(dc, isMedia);
            TelegramWsConn? ws = TakeFromPool(new PoolKey(dc, isMedia, isTestDc));
            if (ws is null)
            {
                try
                {
                    ws = await TryConnectWsAsync(UniversalWsTargetIp, domain, isTestDc, TimeSpan.FromSeconds(10), linked.Token);
                }
                catch (Exception ex)
                {
                    _log?.Invoke($"Telegram: WebSocket до {domain} недоступен ({ex.Message}). Используется прямое TCP-соединение.");
                }
                EnsureRefill(new PoolKey(dc, isMedia, isTestDc), domain, isTestDc);
            }

            if (ws is not null)
            {
                await ws.SendAsync(relayInit, linked.Token);
                await BridgeWsAsync(stream, ws, crypto, linked.Token);
                ws.Dispose();
                return;
            }

            var fallbackIp = (isTestDc ? DcTestIps : DcDefaultIps).TryGetValue(dc, out var ip) ? ip : UniversalWsTargetIp;
            using var fallback = new TcpClient { NoDelay = true };
            await fallback.ConnectAsync(fallbackIp, 443, linked.Token);
            var fallbackStream = fallback.GetStream();
            await fallbackStream.WriteAsync(relayInit, linked.Token);
            await BridgeTcpAsync(stream, fallbackStream, crypto, linked.Token);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            _log?.Invoke($"Telegram: ошибка соединения: {ex.Message}");
        }
        finally
        {
            client.Dispose();
        }
    }

    private static bool TryParseHandshake(byte[] handshake, byte[] secret, out int dc, out bool isMedia, out byte[] protoTag, out byte[] prekeyAndIv)
    {
        dc = 0;
        isMedia = false;
        protoTag = Array.Empty<byte>();
        prekeyAndIv = Array.Empty<byte>();
        if (handshake.Length < HandshakeLength) return false;
        prekeyAndIv = handshake[SkipLength..(SkipLength + PrekeyLength + IvLength)];
        var key = SHA256.HashData(Concat(prekeyAndIv[..PrekeyLength], secret));
        using var decryptor = new AesCtr(key, prekeyAndIv[PrekeyLength..]);
        var plain = (byte[])handshake.Clone();
        decryptor.Transform(plain, 0, plain.Length);
        protoTag = plain[ProtoTagPosition..(ProtoTagPosition + 4)];
        if (!protoTag.SequenceEqual(ProtoTagAbridged) &&
            !protoTag.SequenceEqual(ProtoTagIntermediate) &&
            !protoTag.SequenceEqual(ProtoTagSecure)) return false;
        dc = (short)(plain[DcIndexPosition] | (plain[DcIndexPosition + 1] << 8));
        isMedia = dc < 0;
        dc = Math.Abs(dc);
        return dc > 0;
    }

    private static byte[] GenerateRelayInit(byte[] protoTag, short dcIndex)
    {
        while (true)
        {
            var result = RandomNumberGenerator.GetBytes(HandshakeLength);
            if (result[0] == ReservedFirstByte) continue;
            if (ReservedStarts.Any(start => start.AsSpan().SequenceEqual(result.AsSpan(0, 4)))) continue;
            if (result[4] == 0 && result[5] == 0 && result[6] == 0 && result[7] == 0) continue;

            using var encryptor = new AesCtr(result[SkipLength..(SkipLength + PrekeyLength)], result[(SkipLength + PrekeyLength)..(SkipLength + PrekeyLength + IvLength)]);
            var tailPlain = new byte[8];
            Array.Copy(protoTag, 0, tailPlain, 0, 4);
            tailPlain[4] = (byte)(dcIndex & 0xFF);
            tailPlain[5] = (byte)((dcIndex >> 8) & 0xFF);
            RandomNumberGenerator.Fill(tailPlain.AsSpan(6, 2));

            var keystream = (byte[])result.Clone();
            encryptor.Transform(keystream, 0, keystream.Length);
            for (var i = ProtoTagPosition; i < HandshakeLength; i++)
            {
                var ks = (byte)(keystream[i] ^ result[i]);
                result[i] = (byte)(tailPlain[i - ProtoTagPosition] ^ ks);
            }
            return result;
        }
    }

    private CryptoCtx BuildCryptoContext(byte[] prekeyAndIv, byte[] relayInit)
    {
        var cltDecKey = SHA256.HashData(Concat(prekeyAndIv[..PrekeyLength], _secret));
        var cltDec = new AesCtr(cltDecKey, prekeyAndIv[PrekeyLength..]);
        var reversed = Reverse(prekeyAndIv);
        var cltEncKey = SHA256.HashData(Concat(reversed[..PrekeyLength], _secret));
        var cltEnc = new AesCtr(cltEncKey, reversed[PrekeyLength..]);
        cltDec.FastForward(HandshakeLength);

        var tgEnc = new AesCtr(relayInit[SkipLength..(SkipLength + PrekeyLength)], relayInit[(SkipLength + PrekeyLength)..(SkipLength + PrekeyLength + IvLength)]);
        var relayReversed = Reverse(relayInit[SkipLength..(SkipLength + PrekeyLength + IvLength)]);
        var tgDec = new AesCtr(relayReversed[..32], relayReversed[32..48]);
        tgEnc.FastForward(HandshakeLength);

        return new CryptoCtx(cltDec, cltEnc, tgEnc, tgDec);
    }

    private static async Task BridgeWsAsync(NetworkStream client, TelegramWsConn ws, CryptoCtx crypto, CancellationToken cancellationToken)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var up = Task.Run(async () =>
        {
            var buffer = new byte[65536];
            try
            {
                while (!linked.IsCancellationRequested)
                {
                    var read = await client.ReadAsync(buffer, linked.Token);
                    if (read == 0) break;
                    crypto.CltDec.Transform(buffer, 0, read);
                    crypto.TgEnc.Transform(buffer, 0, read);
                    await ws.SendAsync(buffer.AsSpan(0, read).ToArray(), linked.Token);
                }
            }
            catch { }
            finally { linked.Cancel(); }
        }, linked.Token);
        var down = Task.Run(async () =>
        {
            try
            {
                while (!linked.IsCancellationRequested)
                {
                    var data = await ws.ReceiveAsync(linked.Token);
                    if (data is null) break;
                    crypto.TgDec.Transform(data, 0, data.Length);
                    crypto.CltEnc.Transform(data, 0, data.Length);
                    await client.WriteAsync(data, linked.Token);
                }
            }
            catch { }
            finally { linked.Cancel(); }
        }, linked.Token);
        await Task.WhenAny(up, down);
    }

    private static async Task BridgeTcpAsync(NetworkStream client, NetworkStream upstream, CryptoCtx crypto, CancellationToken cancellationToken)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var up = Task.Run(async () =>
        {
            var buffer = new byte[65536];
            try
            {
                while (!linked.IsCancellationRequested)
                {
                    var read = await client.ReadAsync(buffer, linked.Token);
                    if (read == 0) break;
                    crypto.CltDec.Transform(buffer, 0, read);
                    crypto.TgEnc.Transform(buffer, 0, read);
                    await upstream.WriteAsync(buffer.AsMemory(0, read), linked.Token);
                }
            }
            catch { }
            finally { linked.Cancel(); }
        }, linked.Token);
        var down = Task.Run(async () =>
        {
            var buffer = new byte[65536];
            try
            {
                while (!linked.IsCancellationRequested)
                {
                    var read = await upstream.ReadAsync(buffer, linked.Token);
                    if (read == 0) break;
                    crypto.TgDec.Transform(buffer, 0, read);
                    crypto.CltEnc.Transform(buffer, 0, read);
                    await client.WriteAsync(buffer.AsMemory(0, read), linked.Token);
                }
            }
            catch { }
            finally { linked.Cancel(); }
        }, linked.Token);
        await Task.WhenAny(up, down);
    }

    private TelegramWsConn? TakeFromPool(PoolKey key)
    {
        if (!_pool.TryGetValue(key, out var bag)) return null;
        while (bag.TryTake(out var item))
        {
            if ((DateTime.UtcNow - item.Created).TotalSeconds > PoolMaxAgeSeconds)
            {
                item.Connection.Dispose();
                continue;
            }
            return item.Connection;
        }
        return null;
    }

    private void EnsureRefill(PoolKey key, string domain, bool isTestDc)
    {
        if (_refillAfter.TryGetValue(key, out var after) && DateTime.UtcNow < after) return;
        if (!_refilling.TryAdd(key, 1)) return;
        _ = Task.Run(async () =>
        {
            try
            {
                var bag = _pool.GetOrAdd(key, _ => new ConcurrentBag<PooledConnection>());
                var needed = PoolSize - bag.Count;
                if (needed <= 0) return;
                var tasks = new List<Task<TelegramWsConn?>>();
                for (var i = 0; i < needed; i++)
                    tasks.Add(TryConnectWsAsync(UniversalWsTargetIp, domain, isTestDc, TimeSpan.FromSeconds(10), CancellationToken.None));
                var results = await Task.WhenAll(tasks);
                var connected = 0;
                foreach (var ws in results)
                {
                    if (ws is null) continue;
                    bag.Add(new PooledConnection(ws, DateTime.UtcNow));
                    connected++;
                }
                if (connected > 0)
                {
                    _refillAfter.TryRemove(key, out _);
                    _refillFailures.TryRemove(key, out _);
                }
                else
                {
                    var failures = _refillFailures.AddOrUpdate(key, 1, (_, value) => value + 1);
                    var delay = Math.Min(60, 2 * Math.Pow(2, Math.Min(failures - 1, 6)));
                    _refillAfter[key] = DateTime.UtcNow.AddSeconds(delay);
                }
            }
            catch { }
            finally { _refilling.TryRemove(key, out _); }
        });
    }

    private static async Task<TelegramWsConn?> TryConnectWsAsync(string targetIp, string domain, bool isTestDc, TimeSpan timeout, CancellationToken cancellationToken)
    {
        using var timeoutSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutSource.CancelAfter(timeout);
        try
        {
            return await TelegramWsConn.ConnectAsync(targetIp, domain, isTestDc, timeoutSource.Token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return null;
        }
        catch
        {
            return null;
        }
    }

    private static string WsDomain(int dc, bool isMedia)
    {
        if (dc == 203) dc = 2;
        return isMedia ? $"kws{dc}-1.web.telegram.org" : $"kws{dc}.web.telegram.org";
    }

    private static async Task<bool> ReadExactAsync(Stream stream, byte[] buffer, CancellationToken cancellationToken)
    {
        var offset = 0;
        while (offset < buffer.Length)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(offset), cancellationToken);
            if (read == 0) return offset == 0;
            offset += read;
        }
        return true;
    }

    private static byte[] Concat(byte[] first, byte[]? second)
    {
        var result = new byte[first.Length + (second?.Length ?? 0)];
        Array.Copy(first, 0, result, 0, first.Length);
        if (second is not null) Array.Copy(second, 0, result, first.Length, second.Length);
        return result;
    }

    private static byte[] Reverse(byte[] source)
    {
        var result = (byte[])source.Clone();
        Array.Reverse(result);
        return result;
    }

    private readonly record struct PoolKey(int Dc, bool Media, bool Test);
    private readonly record struct PooledConnection(TelegramWsConn Connection, DateTime Created);

    private sealed class CryptoCtx : IDisposable
    {
        public CryptoCtx(AesCtr cltDec, AesCtr cltEnc, AesCtr tgEnc, AesCtr tgDec)
        {
            CltDec = cltDec;
            CltEnc = cltEnc;
            TgEnc = tgEnc;
            TgDec = tgDec;
        }

        public AesCtr CltDec { get; }
        public AesCtr CltEnc { get; }
        public AesCtr TgEnc { get; }
        public AesCtr TgDec { get; }

        public void Dispose()
        {
            CltDec.Dispose();
            CltEnc.Dispose();
            TgEnc.Dispose();
            TgDec.Dispose();
        }
    }
}