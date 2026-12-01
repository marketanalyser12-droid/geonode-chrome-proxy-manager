using System.ComponentModel;
using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;

namespace GeonodeChromeProxyManager;

internal sealed class MainForm : Form
{
    private readonly TextBox host = new() { Text = "proxy.geonode.io", AccessibleName = "Proxy hostname" };
    private readonly TextBox port = new() { Text = "9000", AccessibleName = "Proxy port", MaxLength = 5 };
    private readonly ComboBox transport = new() { DropDownStyle = ComboBoxStyle.DropDownList, AccessibleName = "Proxy transport" };
    private readonly TextBox username = new() { AccessibleName = "Proxy username", MaxLength = 512 };
    private readonly TextBox password = new() { UseSystemPasswordChar = true, AccessibleName = "Proxy password", MaxLength = 1024 };
    private readonly Button connect = new() { Text = "Open Chrome", AutoSize = true };
    private readonly Button check = new() { Text = "Check proxy IP", AutoSize = true };
    private readonly Label status = new() { Text = "Disconnected", AutoSize = true, MaximumSize = new(460, 0) };
    private readonly Label ip = new() { AutoSize = true, MaximumSize = new(460, 0) };
    private readonly System.Windows.Forms.Timer browserMonitor = new() { Interval = 750 };
    private ProxyRelay? relay;
    private ChromeSession? browser;
    private bool busy;
    private bool allowClose;
    private bool closeRequested;

    public MainForm()
    {
        Text = "Geonode Chrome Proxy Manager";
        StartPosition = FormStartPosition.CenterScreen;
        Font = new Font("Segoe UI", 10);
        AutoScaleMode = AutoScaleMode.Dpi;
        ClientSize = new Size(550, 470);
        MinimumSize = new Size(510, 505);
        transport.Items.AddRange(["HTTP (http:// proxy URL)", "HTTPS (https:// proxy URL)"]);
        transport.SelectedIndex = 0;
        host.MaxLength = 253;

        var viewport = new Panel { Dock = DockStyle.Fill, AutoScroll = true };
        Controls.Add(viewport);
        var table = new TableLayoutPanel
        {
            Dock = DockStyle.Top, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink,
            ColumnCount = 2, Padding = new Padding(22)
        };
        table.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 115));
        table.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        viewport.Controls.Add(table);
        AddWide(new Label
        {
            Text = "Geonode Chrome Proxy Manager",
            Font = new Font(Font, FontStyle.Bold),
            AutoSize = true,
            Margin = new Padding(3, 3, 3, 12)
        });
        AddWide(new Label
        {
            Text = "Use the endpoint and credentials from your Geonode dashboard.",
            AutoSize = true,
            Margin = new Padding(3, 0, 3, 13)
        });
        AddField("Hostname", host);
        AddField("Port", port);
        AddField("Transport", transport);
        AddField("Username", username);
        AddField("Password", password);
        var buttons = new FlowLayoutPanel { AutoSize = true, Dock = DockStyle.Fill, Margin = new Padding(0, 9, 0, 7) };
        buttons.Controls.AddRange([connect, check]);
        AddWide(buttons);
        AddWide(status);
        AddWide(ip);
        AcceptButton = connect;

        connect.Click += async (_, _) => await RunAsync(async () =>
        {
            if (browser is null)
                await ConnectAsync();
            else
                await DisconnectAsync("Disconnected");
        });
        check.Click += async (_, _) => await RunAsync(CheckIpAsync);
        browserMonitor.Tick += async (_, _) =>
        {
            if (!busy && browser?.HasExited == true)
                await RunAsync(() => DisconnectAsync("Chrome closed"));
            else if (relay?.LastFailure is string failure)
                status.Text = $"Last Chrome tunnel failure: {failure}";
        };
        browserMonitor.Start();

        void AddWide(Control control)
        {
            var row = table.RowCount++;
            table.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            table.Controls.Add(control, 0, row);
            table.SetColumnSpan(control, 2);
        }

        void AddField(string caption, Control input)
        {
            var row = table.RowCount++;
            table.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            table.Controls.Add(new Label { Text = caption, Anchor = AnchorStyles.Left, AutoSize = true }, 0, row);
            input.Dock = DockStyle.Fill;
            table.Controls.Add(input, 1, row);
        }
    }

    private ProxyEndpoint ReadEndpoint() =>
        new(host.Text, port.Text, transport.SelectedIndex == 1, username.Text, password.Text);

    private async Task ConnectAsync()
    {
        var nextRelay = new ProxyRelay(ReadEndpoint());
        try
        {
            browser = ChromeSession.Start(nextRelay.Port);
            relay = nextRelay;
            status.Text = "Chrome opened in a separate proxy session.";
        }
        catch
        {
            await nextRelay.DisposeAsync();
            throw;
        }
    }

    private async Task DisconnectAsync(string message)
    {
        var currentBrowser = browser;
        var currentRelay = relay;
        browser = null;
        relay = null;
        ip.Text = "";
        try
        {
            if (currentBrowser is not null)
                await currentBrowser.DisposeAsync();
        }
        finally
        {
            if (currentRelay is not null)
                await currentRelay.DisposeAsync();
        }
        status.Text = message;
    }

    private async Task CheckIpAsync()
    {
        // Keep Chrome background requests from overwriting the result of this specific check.
        var endpoint = ReadEndpoint();
        await using var probe = new ProxyRelay(endpoint);
        ip.Text = "Checking the proxy through ipify…";
        try
        {
            using var handler = new HttpClientHandler
            {
                Proxy = new WebProxy($"http://127.0.0.1:{probe.Port}"),
                AllowAutoRedirect = false,
                UseCookies = false
            };
            using var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(30) };
            var result = await client.GetFromJsonAsync<Dictionary<string, string>>("https://api.ipify.org?format=json");
            ip.Text = result is not null && result.TryGetValue("ip", out var address) &&
                IPAddress.TryParse(address, out var verified) ? $"Proxy IP for this request: {verified}" :
                "The IP check returned an unexpected response.";
        }
        catch (HttpRequestException error)
        {
            ip.Text = probe.LastFailure ?? (error.StatusCode is { } code
                ? $"The IP check service returned HTTP {(int)code}."
                : "The IP check could not complete the HTTPS request to ipify.");
        }
        catch (OperationCanceledException) { ip.Text = probe.LastFailure ?? "The IP check timed out."; }
        catch (System.Text.Json.JsonException) { ip.Text = "The IP check returned an unexpected response."; }
    }

    private async Task RunAsync(Func<Task> action)
    {
        busy = true;
        UpdateControls();
        try { await action(); }
        catch (ArgumentException error) { status.Text = error.Message; }
        catch (InvalidOperationException error) { status.Text = error.Message; }
        catch (Exception error) when (error is IOException or SocketException or Win32Exception or
            UnauthorizedAccessException or OperationCanceledException)
        {
            status.Text = "The operation failed. Check that Chrome and the network are available.";
        }
        finally
        {
            busy = false;
            UpdateControls();
            if (closeRequested && !IsDisposed)
                BeginInvoke(Close);
        }
    }

    private void UpdateControls()
    {
        var editing = !busy && browser is null;
        foreach (var field in new Control[] { host, port, transport, username, password })
            field.Enabled = editing;
        connect.Text = browser is null ? "Open Chrome" : "Close Chrome session";
        connect.Enabled = !busy;
        check.Enabled = !busy;
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        base.OnFormClosing(e);
        if (allowClose)
            return;
        e.Cancel = true;
        closeRequested = true;
        if (!busy)
            _ = FinishClosingAsync();
    }

    private async Task FinishClosingAsync()
    {
        browserMonitor.Dispose();
        await RunAsync(() => DisconnectAsync("Disconnected"));
        allowClose = true;
        Close();
    }
}
