using GeonodeChromeProxyManager;

var password = await Console.In.ReadLineAsync() ?? throw new IOException("Missing test fixture input.");
await using var relay = new ProxyRelay(new ProxyEndpoint("127.0.0.1", args[0], false, "fixture", password));
Console.WriteLine(relay.Port);
await Console.In.ReadLineAsync();
