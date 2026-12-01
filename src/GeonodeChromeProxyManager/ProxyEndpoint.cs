using System.Globalization;

namespace GeonodeChromeProxyManager;

internal sealed class ProxyEndpoint
{
    public string Host { get; }
    public int Port { get; }
    public bool UseTls { get; }
    public string Username { get; }
    public string Password { get; }

    public ProxyEndpoint(string host, string port, bool useTls, string username, string password)
    {
        host = host.Trim();
        if (Uri.CheckHostName(host) == UriHostNameType.Unknown)
            throw new ArgumentException("Enter a proxy hostname or IP address.");
        if (!int.TryParse(port, NumberStyles.None, CultureInfo.InvariantCulture, out var number) ||
            number is < 1 or > 65535)
            throw new ArgumentException("Enter a proxy port between 1 and 65535.");
        username = username.Trim();
        if (username.Length == 0 || username.Contains(':') || username.Any(char.IsControl) ||
            password.Length == 0 || password.Any(char.IsControl))
            throw new ArgumentException("Enter a valid proxy username and password.");

        Host = host.Trim('[', ']');
        Port = number;
        UseTls = useTls;
        Username = username;
        Password = password;
    }
}
