using System.Collections.Concurrent;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Text;

namespace GeonodeChromeProxyManager;

internal sealed class ProxyRelay : IAsyncDisposable
{
    private static readonly Encoding HeaderEncoding = Encoding.Latin1;
    private static readonly byte[] HeaderEnd = "\r\n\r\n"u8.ToArray();
    private readonly TcpListener listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource shutdown = new();
    private readonly ConcurrentDictionary<int, Task> clients = new();
    private readonly Dictionary<CancellationTokenSource, (string Target, Socket Browser)> tunnels = new();
    private readonly ProxyEndpoint endpoint;
    private readonly string authorization;
    private readonly Task acceptLoop;
    private int connectionId;

    public ProxyRelay(ProxyEndpoint endpoint)
    {
        this.endpoint = endpoint;
        authorization = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{endpoint.Username}:{endpoint.Password}"));
        listener.Start();
        Port = ((IPEndPoint)listener.LocalEndpoint).Port;
        acceptLoop = AcceptAsync();
    }

    public int Port { get; }
    private string? lastFailure;
    public string? LastFailure => Volatile.Read(ref lastFailure);

    private async Task AcceptAsync()
    {
        try
        {
            while (!shutdown.IsCancellationRequested)
            {
                var browser = await listener.AcceptTcpClientAsync(shutdown.Token).ConfigureAwait(false);
                var id = ++connectionId;
                var task = HandleAsync(browser, shutdown.Token);
                clients[id] = task;
                _ = task.ContinueWith(completed => clients.TryRemove(id, out var _),
                    CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            }
        }
        catch (OperationCanceledException) when (shutdown.IsCancellationRequested) { }
        catch (SocketException) when (shutdown.IsCancellationRequested) { }
    }

    private async Task HandleAsync(TcpClient browser, CancellationToken token)
    {
        using (browser)
        using (var gateway = new TcpClient())
        using (var lifetime = CancellationTokenSource.CreateLinkedTokenSource(token))
        using (var handshake = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token))
        {
            token = lifetime.Token;
            var browserStream = browser.GetStream();
            var replyStarted = false;
            string? destination = null;
            var stage = "connecting to the proxy gateway";
            try
            {
                handshake.CancelAfter(TimeSpan.FromSeconds(20));
                var deadline = handshake.Token;
                var request = await ReadHeaderAsync(browserStream, deadline).ConfigureAwait(false);
                if (request is null)
                    return;
                var lines = request.Value.Text.Split("\r\n");
                var start = lines[0].Split(' ');
                if (start.Length != 3 || start[2] is not ("HTTP/1.0" or "HTTP/1.1"))
                {
                    await ReplyAsync(browserStream, "400 Bad Request", token).ConfigureAwait(false);
                    return;
                }
                var connect = start[0].Equals("CONNECT", StringComparison.Ordinal);
                if (!ValidTarget(start[1], connect))
                {
                    await ReplyAsync(browserStream, "400 Bad Request", token).ConfigureAwait(false);
                    return;
                }
                if (!connect && new Uri(start[1]).Host.Equals("geonode-control.invalid", StringComparison.OrdinalIgnoreCase))
                {
                    await HandleControlAsync(browserStream, start, lines, token).ConfigureAwait(false);
                    return;
                }

                if (connect)
                {
                    destination = start[1];
                    lock (tunnels) tunnels.Add(lifetime, (destination, browser.Client));
                }
                handshake.CancelAfter(TimeSpan.FromSeconds(20));
                await gateway.ConnectAsync(endpoint.Host, endpoint.Port, deadline).ConfigureAwait(false);
                await using var gatewayNetwork = gateway.GetStream();
                await using var tls = endpoint.UseTls ? new SslStream(gatewayNetwork) : null;
                if (tls is not null)
                {
                    stage = "negotiating TLS with the proxy gateway";
                    await tls.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
                    {
                        TargetHost = endpoint.Host
                    }, deadline).ConfigureAwait(false);
                }
                stage = "requesting a tunnel from the proxy gateway";
                Stream upstream = tls is null ? gatewayNetwork : tls;
                var forwarded = connect
                    ? $"CONNECT {start[1]} HTTP/1.1\r\nHost: {start[1]}\r\nProxy-Authorization: Basic {authorization}\r\n\r\n"
                    : RewriteRequest(lines);
                await upstream.WriteAsync(HeaderEncoding.GetBytes(forwarded), deadline).ConfigureAwait(false);

                if (connect)
                {
                    var response = await ReadHeaderAsync(upstream, deadline).ConfigureAwait(false);
                    var status = response?.Text.Split("\r\n", 2)[0].Split(' ', 3, StringSplitOptions.RemoveEmptyEntries);
                    if (response is null || status is not { Length: >= 2 } ||
                        status[0] is not ("HTTP/1.0" or "HTTP/1.1") || status[1].Length != 3 ||
                        !status[1].All(char.IsAsciiDigit) || !int.TryParse(status[1], out var code))
                    {
                        Volatile.Write(ref lastFailure, $"{destination} — Invalid proxy response. Check the endpoint protocol and port.");
                        await ReplyAsync(browserStream, "502 Upstream Tunnel Failed", token).ConfigureAwait(false);
                        return;
                    }
                    if (code is < 200 or >= 300)
                    {
                        Volatile.Write(ref lastFailure, $"{destination} — HTTP {code}. {ExplainStatus(code)}");
                        await ReplyAsync(browserStream, code == 407
                            ? "502 Proxy Authentication Failed" : "502 Upstream Tunnel Failed", token).ConfigureAwait(false);
                        return;
                    }
                    replyStarted = true;
                    await browserStream.WriteAsync("HTTP/1.1 200 Connection Established\r\n\r\n"u8.ToArray(), deadline)
                        .ConfigureAwait(false);
                    await browserStream.WriteAsync(response.Value.Trailing, deadline).ConfigureAwait(false);
                }
                await upstream.WriteAsync(request.Value.Trailing, deadline).ConfigureAwait(false);
                replyStarted = true;

                using var relayFinished = CancellationTokenSource.CreateLinkedTokenSource(token);
                var upload = browserStream.CopyToAsync(upstream, relayFinished.Token);
                var download = upstream.CopyToAsync(browserStream, relayFinished.Token);
                if (await Task.WhenAny(upload, download).ConfigureAwait(false) == upload && upload.IsCompletedSuccessfully)
                {
                    if (tls is null)
                        gateway.Client.Shutdown(SocketShutdown.Send);
                    else
                        await tls.ShutdownAsync().WaitAsync(token).ConfigureAwait(false);
                    await download.ConfigureAwait(false);
                }
                relayFinished.Cancel();
                await Task.WhenAll(upload, download).ConfigureAwait(false);
            }
            catch (Exception error) when (error is IOException or SocketException or
                OperationCanceledException or FormatException or System.Security.Authentication.AuthenticationException)
            {
                if (!replyStarted && !token.IsCancellationRequested)
                {
                    if (destination is not null)
                    {
                        var reason = error switch
                        {
                            OperationCanceledException => "Timed out.",
                            SocketException { SocketErrorCode: SocketError.HostNotFound or SocketError.NoData or SocketError.TryAgain }
                                => "DNS lookup failed. Check the proxy hostname.",
                            SocketException { SocketErrorCode: SocketError.ConnectionRefused }
                                => "Connection refused. Check the proxy hostname and port.",
                            System.Security.Authentication.AuthenticationException => "Check the gateway protocol and certificate.",
                            _ => "Check the dashboard hostname, port and HTTP/HTTPS transport."
                        };
                        Volatile.Write(ref lastFailure, $"{destination} — Failed while {stage}. {reason}");
                    }
                    try { await ReplyAsync(browserStream, "502 Proxy Connection Failed", token).ConfigureAwait(false); }
                    catch (Exception failure) when (failure is IOException or OperationCanceledException) { }
                }
            }
            finally
            {
                lock (tunnels) tunnels.Remove(lifetime);
            }
        }
    }

    private async Task HandleControlAsync(Stream stream, string[] start, string[] lines, CancellationToken token)
    {
        const string origin = "chrome-extension://odaoefbippadhikhcfilgcdlpegnodcb";
        if (start[0] != "POST" || !lines.Skip(1).Any(line => line.Equals("Origin: " + origin, StringComparison.OrdinalIgnoreCase)) ||
            !lines.Skip(1).Any(line => line.Equals("X-Geonode-Control: 1", StringComparison.OrdinalIgnoreCase)))
        {
            await ReplyAsync(stream, "403 Forbidden", token).ConfigureAwait(false);
            return;
        }
        var path = new Uri(start[1]).AbsolutePath;
        if (path == "/rotate")
        {
            const string header = "X-Geonode-Target:";
            var target = lines.Skip(1).FirstOrDefault(line => line.StartsWith(header, StringComparison.OrdinalIgnoreCase))?[header.Length..].Trim();
            if (target is null || !ValidTarget(target, true))
            {
                await ReplyAsync(stream, "400 Bad Request", token).ConfigureAwait(false);
                return;
            }
            lock (tunnels)
            {
                foreach (var entry in tunnels.ToArray())
                {
                    if (!entry.Value.Target.Equals(target, StringComparison.OrdinalIgnoreCase)) continue;
                    try { entry.Value.Browser.Shutdown(SocketShutdown.Both); }
                    catch (SocketException) { }
                    catch (ObjectDisposedException) { }
                    entry.Key.Cancel();
                }
            }
        }
        else if (path != "/session")
        {
            await ReplyAsync(stream, "404 Not Found", token).ConfigureAwait(false);
            return;
        }
        var response = "HTTP/1.1 204 No Content\r\nX-Geonode-Manager: 1\r\nConnection: close\r\nCache-Control: no-store\r\n\r\n";
        await stream.WriteAsync(Encoding.ASCII.GetBytes(response), token).ConfigureAwait(false);
    }

    private static string ExplainStatus(int code) => code switch
    {
        403 => "Check the options in your dashboard proxy username.",
        407 => "Check the proxy credentials and account authentication settings.",
        411 => "Check your account status with Geonode.",
        464 => "Geonode policy restricts this destination.",
        465 => "No proxy matches the selected location or targeting options.",
        466 or 467 => "Check the account or session bandwidth limit.",
        468 => "This destination is on the account block list.",
        _ => "The proxy gateway declined the tunnel."
    };

    private static bool ValidTarget(string target, bool connect)
    {
        if (target.Any(char.IsControl) || target.Contains('\\'))
            return false;
        if (!connect)
            return Uri.TryCreate(target, UriKind.Absolute, out var url) && url.Scheme == "http" &&
                url.Host.Length > 0 && url.UserInfo.Length == 0 && url.Fragment.Length == 0;

        var separator = target.LastIndexOf(':');
        return separator > 0 && Uri.CheckHostName(target[..separator]) != UriHostNameType.Unknown &&
            int.TryParse(target[(separator + 1)..], out var port) && port is > 0 and <= 65535;
    }

    private string RewriteRequest(string[] lines)
    {
        var headers = lines.Skip(1).Select(line => line.Split(':', 2)).ToArray();
        if (headers.Any(header => header.Length != 2 || header[0].Length == 0 ||
            header[0].Any(value => !char.IsAsciiLetterOrDigit(value) && !"!#$%&'*+-.^_`|~".Contains(value)) ||
            header[1].Any(value => char.IsControl(value) && value != '\t')))
            throw new FormatException("Invalid proxy request header.");

        var dropped = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "Connection", "Proxy-Connection", "Proxy-Authorization", "Keep-Alive", "Upgrade", "TE"
        };
        foreach (var header in headers.Where(header => dropped.Contains(header[0]) &&
            (header[0].Equals("Connection", StringComparison.OrdinalIgnoreCase) ||
             header[0].Equals("Proxy-Connection", StringComparison.OrdinalIgnoreCase))))
            dropped.UnionWith(header[1].Split(',').Select(value => value.Trim()));
        if (dropped.Contains("Host") || dropped.Contains("Transfer-Encoding") || dropped.Contains("Content-Length"))
            throw new FormatException("Invalid connection header.");

        var builder = new StringBuilder().Append(lines[0]).Append("\r\n");
        foreach (var header in headers.Where(header => !dropped.Contains(header[0])))
            builder.Append(header[0]).Append(':').Append(header[1]).Append("\r\n");
        return builder.Append("Connection: close\r\nProxy-Authorization: Basic ")
            .Append(authorization).Append("\r\n\r\n").ToString();
    }

    private static async Task<(string Text, byte[] Trailing)?> ReadHeaderAsync(Stream stream, CancellationToken token)
    {
        const int limit = 64 * 1024;
        var buffer = new byte[limit];
        var length = 0;
        while (length < limit)
        {
            var count = await stream.ReadAsync(buffer.AsMemory(length, Math.Min(4096, limit - length)), token)
                .ConfigureAwait(false);
            if (count == 0)
                return length == 0 ? null : throw new IOException("Incomplete proxy header.");
            var offset = Math.Max(0, length - 3);
            length += count;
            var end = buffer.AsSpan(offset, length - offset).IndexOf(HeaderEnd);
            if (end >= 0)
                return (HeaderEncoding.GetString(buffer, 0, offset + end), buffer[(offset + end + 4)..length]);
        }
        throw new IOException("Proxy header exceeded the size limit.");
    }

    private static Task ReplyAsync(Stream stream, string status, CancellationToken token) =>
        stream.WriteAsync(Encoding.ASCII.GetBytes($"HTTP/1.1 {status}\r\nConnection: close\r\nContent-Length: 0\r\n\r\n"), token)
            .AsTask();

    public async ValueTask DisposeAsync()
    {
        await shutdown.CancelAsync().ConfigureAwait(false);
        listener.Stop();
        await acceptLoop.ConfigureAwait(false);
        await Task.WhenAll(clients.Values).ConfigureAwait(false);
        shutdown.Dispose();
    }
}
