using System.Net;
using System.Net.Sockets;
using System.Text;
using GeonodeChromeProxyManager;

using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
var token = deadline.Token;
using var gateway = new TcpListener(IPAddress.Loopback, 0);
gateway.Start();
var gatewayPort = ((IPEndPoint)gateway.LocalEndpoint).Port;
const string fixtureUser = "fixture-user";
const string fixturePassword = "fixture-only";
var auth = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{fixtureUser}:{fixturePassword}"));
var endpoint = new ProxyEndpoint("127.0.0.1", gatewayPort.ToString(), false, fixtureUser, fixturePassword);
await using var relay = new ProxyRelay(endpoint);

await ExerciseAsync(async upstream =>
{
    var header = await ReadHeaderAsync(upstream);
    Require(header.StartsWith("POST http://example.test/form HTTP/1.1\r\n", StringComparison.Ordinal), "HTTP target");
    Require(header.Contains($"Proxy-Authorization: Basic {auth}\r\n"), "HTTP authentication");
    Require(!header.Contains("client-supplied"), "replace client authentication");
    Require(!header.Contains("X-Remove:"), "strip connection-specific header");
    Require(await ReadAsync(upstream, 4) == "test", "forward POST body");
    await WriteAsync(upstream, "HTTP/1.1 200 OK\r\nConnection: close\r\nContent-Length: 2\r\n\r\nOK");
}, async downstream =>
{
    await WriteAsync(downstream, "POST http://example.test/form HTTP/1.1\r\nHost: example.test\r\n" +
        "Proxy-Authorization: client-supplied\r\nConnection: X-Remove\r\nX-Remove: yes\r\nContent-Length: 4\r\n\r");
    await WriteAsync(downstream, "\ntest");
    Require((await ReadHeaderAsync(downstream)).StartsWith("HTTP/1.1 200 OK"), "HTTP response status");
    Require(await ReadAsync(downstream, 2) == "OK", "forward HTTP response body");
});
Console.WriteLine("PASS HTTP POST, auth replacement, hop-by-hop stripping and response");

await ExerciseAsync(async upstream =>
{
    var header = await ReadHeaderAsync(upstream);
    Require(header.StartsWith("CONNECT example.test:443 HTTP/1.1\r\n"), "CONNECT target");
    Require(header.Contains($"Proxy-Authorization: Basic {auth}\r\n"), "CONNECT authentication");
    await WriteAsync(upstream, "HTTP/1.1 200 OK\r\n\r\nready");
    Require(await ReadAsync(upstream, 4) == "ping", "CONNECT upload");
    await WriteAsync(upstream, "pong");
}, async downstream =>
{
    await WriteAsync(downstream, "CONNECT example.test:443 HTTP/1.1\r\nHost: example.test:443\r\n\r\n");
    Require((await ReadHeaderAsync(downstream)).StartsWith("HTTP/1.1 200"), "CONNECT response");
    Require(await ReadAsync(downstream, 5) == "ready", "keep bytes after CONNECT headers");
    await WriteAsync(downstream, "ping");
    Require(await ReadAsync(downstream, 4) == "pong", "CONNECT download");
});
Console.WriteLine("PASS CONNECT authentication and bidirectional tunnel");

foreach (var (response, expected) in new[]
{
    ("HTTP/1.1 407 Proxy Authentication Required\r\n\r\n", "502 Proxy Authentication Failed"),
    ("BROKEN\r\n\r\n", "502 Upstream Tunnel Failed")
})
{
    await ExerciseAsync(async upstream =>
    {
        await ReadHeaderAsync(upstream);
        await WriteAsync(upstream, response);
    }, async downstream =>
    {
        await WriteAsync(downstream, "CONNECT example.test:443 HTTP/1.1\r\nHost: example.test:443\r\n\r\n");
        Require((await ReadHeaderAsync(downstream)).StartsWith($"HTTP/1.1 {expected}"), expected);
    });
}
Console.WriteLine("PASS CONNECT authentication failure and malformed upstream response");

using (var local = new TcpClient())
{
    await local.ConnectAsync(IPAddress.Loopback, relay.Port, token);
    await WriteAsync(local.GetStream(), "GET / HTTP/1.1\r\nHost: 127.0.0.1\r\n\r\n");
    Require((await ReadHeaderAsync(local.GetStream())).StartsWith("HTTP/1.1 400"), "reject origin-form request");
    Require(!gateway.Pending(), "do not open upstream for rejected request");
}
Console.WriteLine("PASS reject origin-form requests without an upstream connection");

async Task ExerciseAsync(Func<NetworkStream, Task> serve, Func<NetworkStream, Task> request)
{
    async Task ServeAsync()
    {
        using var upstream = await gateway.AcceptTcpClientAsync(token);
        await serve(upstream.GetStream());
    }
    using var downstream = new TcpClient();
    await downstream.ConnectAsync(IPAddress.Loopback, relay.Port, token);
    await Task.WhenAll(ServeAsync(), request(downstream.GetStream()));
}

async Task<string> ReadHeaderAsync(Stream stream)
{
    var value = new StringBuilder();
    while (true)
    {
        value.Append(await ReadAsync(stream, 1));
        if (value.Length >= 4 && value[^4] == '\r' && value[^3] == '\n' && value[^2] == '\r' && value[^1] == '\n')
            return value.ToString();
    }
}

async Task<string> ReadAsync(Stream stream, int count)
{
    var bytes = new byte[count];
    await stream.ReadExactlyAsync(bytes, token);
    return Encoding.ASCII.GetString(bytes);
}

Task WriteAsync(Stream stream, string value) => stream.WriteAsync(Encoding.ASCII.GetBytes(value), token).AsTask();

static void Require(bool condition, string description)
{
    if (!condition)
        throw new InvalidOperationException($"Failed: {description}");
}
