# Geonode Chrome Proxy Manager

A Windows desktop app that opens Google Chrome with an authenticated Geonode HTTP proxy. The per-user installer bundles the .NET runtime and the app's loopback proxy relay. Using the installed app requires Chrome and a Geonode account.

## Use the app

1. Install and open **Geonode Chrome Proxy Manager**.
2. In the Geonode dashboard, generate an HTTP/HTTPS proxy endpoint. Use the dashboard's hostname, port, full username including any targeting or session options, and proxy password. The prefilled hostname and port are a residential HTTP example.
3. Choose **HTTP** for a dashboard endpoint that starts with `http://`, or **HTTPS (TLS to proxy)** for one that starts with `https://`. Both options support browsing HTTPS sites through a CONNECT tunnel. With HTTP transport, the gateway receives the proxy credentials over an unencrypted connection.
4. Use **Check proxy IP** to send one HTTPS request through the configured proxy to ipify and see the exit IP for that request. The exit IP can vary across requests on rotating Geonode endpoints.
5. Select **Open Chrome**. After browsing, select **Close Chrome session** or close the manager.

If Chrome shows `ERR_TUNNEL_CONNECTION_FAILED`, switch to the manager and read **Last Chrome tunnel failure**. Match the hostname to the site you opened because Chrome also makes background requests. **Check proxy IP** tests ipify separately with the same settings. If that check succeeds but another destination fails, use the code shown for the failing destination. If the gateway connection fails before it sends an HTTP status, match the proxy hostname, port and transport to the dashboard endpoint.

[Geonode endpoint guide](https://docs.geonode.com/docs/proxies/guides/proxy-configuration/endpoints) · [Geonode rotating and sticky sessions](https://docs.geonode.com/docs/learn/dashboard/proxies/proxy-configuration/session-type)

The managed session uses a separate temporary Chrome profile. Its browsing data is normally removed when the session closes. Chrome sessions and apps already running with other profiles keep their own network configuration. The app keeps credentials in memory for the duration of use and sends them only to the configured upstream proxy. The loopback relay listens on an ephemeral IPv4 port while active. Programs running on this computer can reach that port. This app does not route system-wide traffic, and browsers can use traffic outside HTTP/HTTPS URL loads. SOCKS5, code signing, scheduled IP rotation in the app, and saved credential profiles are outside this version.

## Build and verify

Install the .NET 8 SDK and Inno Setup 6.5 or later. From PowerShell on 64-bit Windows, run:

```powershell
dotnet run --project tests/ProxySmoke -c Release
./installer/Build-Windows.ps1
./installer/Test-Installer.ps1
```

Pass `-CompilerPath` to the build script if `ISCC.exe` is in a custom location. The build produces an unsigned `artifacts/Setup.exe` and `artifacts/SHA256SUMS.txt` for Windows x64. Run the installer smoke test in a Windows account where the app is not installed. It installs into a temporary folder, starts the installed desktop app, and uninstalls it. The relay smoke tests use an in-process simulated proxy. A live Geonode test requires valid account credentials and traffic allowance.

The **Windows installer** GitHub Actions workflow runs both smoke tests and uploads the installer and its SHA-256 checksum after they pass.
