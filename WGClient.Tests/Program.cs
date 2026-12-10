using System.Buffers.Binary;
using System.Globalization;
using System.IO;
using System.IO.Pipes;
using System.Net;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using WGClient.Core;
using WGClient.ViewModels;

var passed = 0;
var failed = 0;

void Run(string name, Action test)
{
    try
    {
        test();
        passed++;
    }
    catch (Exception ex)
    {
        failed++;
        Console.Error.WriteLine($"FAIL {name}: {ex.Message}");
    }
}

void Assert(bool condition, string message)
{
    if (!condition) throw new Exception(message);
}

void AssertEqual<T>(T expected, T actual, string? label = null)
{
    if (!EqualityComparer<T>.Default.Equals(expected, actual))
        throw new Exception($"{label ?? "Mismatch"}: expected <{expected}>, got <{actual}>");
}

Run("Cidr.IsValid strict IPv4/IPv6", () =>
{
    Assert(Cidr.IsValid("10.8.0.2/32"), "valid v4 /32");
    Assert(Cidr.IsValid("192.168.1.0/24"), "valid v4 /24");
    Assert(Cidr.IsValid("0.0.0.0/0"), "valid v4 /0");
    Assert(Cidr.IsValid("10.8.0.2"), "valid bare v4");
    Assert(Cidr.IsValid("2001:db8::/32"), "valid v6");
    Assert(Cidr.IsValid("::/0"), "valid v6 /0");

    Assert(!Cidr.IsValid("10"), "reject single-int v4");
    Assert(!Cidr.IsValid("192.168.1/24"), "reject 3-octet v4");
    Assert(!Cidr.IsValid("010.0.0.1/32"), "reject octal/leading zero v4");
    Assert(!Cidr.IsValid("fe80::1%eth0/64"), "reject v6 scope id");
    Assert(!Cidr.IsValid("10.0.0.0/+24"), "reject +prefix");
    Assert(!Cidr.IsValid("10.0.0.0/-1"), "reject -prefix");
    Assert(!Cidr.IsValid("10.0.0.0/33"), "reject v4 /33");
    Assert(!Cidr.IsValid("2001:db8::/129"), "reject v6 /129");
    Assert(!Cidr.IsValid("10.0.0.1/24/8"), "reject double slash");
});

Run("Cidr.TryParseV4 rejects double slash and shortened IPv4", () =>
{
    Assert(Cidr.TryParseV4("192.168.1.37/24", out var s, out var e), "valid /24");
    AssertEqual(0xC0A80100u, s, "start");
    AssertEqual(0xC0A801FFu, e, "end");
    Assert(!Cidr.TryParseV4("10.0.0.1/24/foo", out _, out _), "double slash");
    Assert(!Cidr.TryParseV4("192.168.1/24", out _, out _), "shortened v4");
    Assert(!Cidr.TryParseV4("10.0.0.1/+24", out _, out _), "plus prefix");
});

Run("Cidr.IsValidDnsEntry", () =>
{
    Assert(Cidr.IsValidDnsEntry("1.1.1.1"), "v4");
    Assert(Cidr.IsValidDnsEntry("2606:4700:4700::1111"), "v6");
    Assert(Cidr.IsValidDnsEntry("fritz.box"), "search domain");
    Assert(Cidr.IsValidDnsEntry("corp.internal"), "search domain 2");
    Assert(Cidr.IsValidDnsEntry("_msdcs.corp"), "underscore search domain");
    Assert(Cidr.IsValidDnsEntry("corp.example."), "trailing dot");
    Assert(Cidr.IsValidDnsEntry("büro.example"), "IDN");
    Assert(!Cidr.IsValidDnsEntry("a..b"), "empty label");
    Assert(!Cidr.IsValidDnsEntry("010.0.0.1"), "leading-zero v4 not accepted for new entries");
    Assert(!Cidr.IsValidDnsEntry("192.168.1.1/24"), "reject cidr");
    Assert(!Cidr.IsValidDnsEntry("192.168.1"), "reject shortened v4");
    Assert(!Cidr.IsValidDnsEntry("fe80::1%eth0"), "reject v6 scope");
    Assert(!Cidr.IsValidDnsEntry("1.1.1.1=x"), "reject equals");
    Assert(!Cidr.IsValidDnsEntry("1.1.1.1#c"), "reject hash");
});

Run("Cidr.SubtractV4 excludes local ranges", () =>
{
    var rest = Cidr.SubtractV4("0.0.0.0/0", Cidr.LocalV4Ranges);
    Assert(Cidr.ContainsV4(rest, IPAddress.Parse("1.1.1.1")), "public ip included");
    Assert(!Cidr.ContainsV4(rest, IPAddress.Parse("192.168.178.1")), "lan excluded");
    Assert(!Cidr.ContainsV4(rest, IPAddress.Parse("10.0.0.5")), "10/8 excluded");
    Assert(!Cidr.ContainsV4(rest, IPAddress.Parse("172.16.0.1")), "172.16/12 excluded");
    Assert(!Cidr.ContainsV4(rest, IPAddress.Parse("169.254.1.1")), "link-local excluded");
    Assert(!Cidr.ContainsV4(rest, IPAddress.Parse("224.0.0.251")), "mDNS excluded");
});

Run("TunnelStore.SanitizeName reserved device names and dots", () =>
{
    AssertEqual("_CON", TunnelStore.SanitizeName("CON"));
    AssertEqual("_nul", TunnelStore.SanitizeName("nul"));
    AssertEqual("_COM1", TunnelStore.SanitizeName("COM1"));
    AssertEqual("_LPT9.vpn", TunnelStore.SanitizeName("LPT9.vpn"));
    AssertEqual("tunnel", TunnelStore.SanitizeName("."));
    AssertEqual("tunnel", TunnelStore.SanitizeName(".."));
    AssertEqual("tunnel", TunnelStore.SanitizeName("..."));
    AssertEqual("foo", TunnelStore.SanitizeName("..foo.."));
    AssertEqual("Buero_Sued", TunnelStore.SanitizeName("Büro Süd"));
    AssertEqual(32, TunnelStore.SanitizeName(new string('a', 40)).Length);
    // Idempotenz
    foreach (var sample in new[] { "CON", "nul.conf", "..", "Büro", "home-1" })
        AssertEqual(TunnelStore.SanitizeName(sample), TunnelStore.SanitizeName(TunnelStore.SanitizeName(sample)));
});

const string SampleConfig = """
    [Interface]
    PrivateKey = AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA=
    Address = 10.8.0.2/32
    DNS = 1.1.1.1

    [Peer]
    PublicKey = BBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBB=
    PresharedKey = CCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCC=
    AllowedIPs = 0.0.0.0/0, ::/0
    Endpoint = vpn.example.com:51820
    PersistentKeepalive = 25
    """;

Run("ConfigBuilder AllowLan routes all IPv6 except local ranges and clears Endpoint", () =>
{
    var original = WgConfig.Parse(SampleConfig);
    var opts = TunnelOptions.FromConfig(original);
    opts.PreserveImportedRoutes = false;
    opts.AllowLan = true;
    opts.IncludeIPv6 = true;
    opts.Endpoint = "";
    opts.PersistentKeepalive = 0;

    var built = ConfigBuilder.Build(original, opts);
    var peer = built.Peers.Single();
    var allowed = ConfigBuilder.SplitList(peer.Get("AllowedIPs"));
    var v6 = allowed.Where(r => r.Contains(':')).Select(r => System.Net.IPNetwork.Parse(r)).ToList();
    bool Routed(string ip) => v6.Any(n => n.Contains(IPAddress.Parse(ip)));
    Assert(Routed("2606:4700::1"), "global unicast routed");
    Assert(Routed("64:ff9b::808:808"), "NAT64 routed");
    Assert(Routed("64:ff9b:1::1"), "local-use NAT64 routed");
    Assert(Routed("fec0::1") && Routed("fe00::1") && Routed("f800::1"), "other ranges routed");
    Assert(!Routed("fe80::1"), "link-local stays local");
    Assert(!Routed("fd00::1") && !Routed("fc00::1"), "ULA stays local");
    Assert(!Routed("ff02::fb"), "multicast stays local");
    Assert(!allowed.Contains("::/0"), "no v6 default route");
    Assert(peer.Get("Endpoint") is null, "endpoint cleared");
    Assert(peer.Get("PersistentKeepalive") is null, "keepalive cleared");
    Assert(!ConfigBuilder.HasKillSwitch(built), "no kill switch with allow lan");
});

Run("Pre-1.4.3 profile with blank Endpoint keeps imported endpoint", () =>
{
    var original = WgConfig.Parse(SampleConfig);
    var legacyJson = """{ "Dns": "1.1.1.1", "Mode": "FullTunnel", "KillSwitch": true, "IncludeIPv6": true, "PreserveImportedRoutes": true, "Endpoint": "" }""";
    var json = new System.Text.Json.JsonSerializerOptions { Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() } };
    var legacy = System.Text.Json.JsonSerializer.Deserialize<TunnelOptions>(legacyJson, json)!;
    Assert(legacy.EndpointExplicit is null, "legacy flag missing");
    AssertEqual("vpn.example.com:51820", ConfigBuilder.Build(original, legacy).Peers.Single().Get("Endpoint"), "build keeps imported");

    legacy.UpdateImportedDefaults(original);
    AssertEqual("vpn.example.com:51820", legacy.Endpoint, "migrated endpoint");
    Assert(legacy.EndpointExplicit == true, "migrated flag");

    var vm = new TunnelVm("test", original, legacy);
    AssertEqual("vpn.example.com:51820", vm.Endpoint, "vm shows endpoint");
    Assert(vm.TryGetOptions(out var saved, out _) && saved.EndpointExplicit == true, "saved as explicit");
});

Run("TunnelVm accepts imported DNS entries WireGuard accepts", () =>
{
    var cfg = WgConfig.Parse(SampleConfig.Replace("DNS = 1.1.1.1", "DNS = 10.0.0.53, _corp.example, 010.0.0.1"));
    var vm = new TunnelVm("test", cfg, TunnelOptions.FromConfig(cfg));
    Assert(!vm.HasValidationError, "no validation error on load");
    Assert(vm.TryGetOptions(out var opts, out _), "imported dns saveable");
    var routes = ConfigBuilder.SplitList(ConfigBuilder.Build(cfg, opts).Peers.Single().Get("AllowedIPs"));
    Assert(!routes.Any(r => r.StartsWith("8.0.0.1") || r.StartsWith("10.0.0.1/")), "non-canonical v4 not routed as server");

    vm.Dns = "10.0.0.53, _corp.example, 010.0.0.1, 192.168.1";
    Assert(!vm.TryGetOptions(out _, out var err) && err!.Contains("192.168.1"), "new shortened v4 rejected");
});

Run("WgConfig Serialize masks secrets", () =>
{
    var cfg = WgConfig.Parse(SampleConfig);
    var masked = cfg.Serialize(maskSecrets: true);
    Assert(!masked.Contains("AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA="), "private key masked");
    Assert(!masked.Contains("CCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCC="), "psk masked");
    Assert(masked.Contains("BBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBB="), "public key visible");
});

Run("WgKeys X25519 RFC 7748 test vector", () =>
{
    // RFC 7748 Section 6.1 Alice private key -> public key
    var privBytes = Convert.FromHexString("77076d0a7318a57d3c16c17251b26645df4c2f87ebc0992ab177fba51db92c2a");
    var expectedPub = Convert.ToBase64String(Convert.FromHexString("8520f0098930a754748b7ddcb43ef75a0dbf3a0d26381af4eba4a98eaa9b4e6a"));
    var pub = WgKeys.PublicKey(Convert.ToBase64String(privBytes));
    AssertEqual(expectedPub, pub, "RFC 7748 pubkey");
    Assert(WgValidation.IsKey(WgKeys.GeneratePrivateKey()), "generated private key valid");
    Assert(WgValidation.IsKey(WgKeys.GeneratePresharedKey()), "generated psk valid");
});

Run("WgValidation.IsEndpoint", () =>
{
    Assert(WgValidation.IsEndpoint("vpn.example.com:51820"), "dns:port");
    Assert(WgValidation.IsEndpoint("1.2.3.4:51820"), "v4:port");
    Assert(WgValidation.IsEndpoint("[2001:db8::1]:51820"), "v6:port");
    Assert(WgValidation.IsEndpoint("[fe80::1%eth0]:51820"), "v6 zone:port");
    Assert(!WgValidation.IsEndpoint("vpn.example.com:0"), "port 0");
    Assert(!WgValidation.IsEndpoint("vpn.example.com:70000"), "port > 65535");
    Assert(!WgValidation.IsEndpoint("vpn.example.com"), "missing port");
    Assert(!WgValidation.IsEndpoint("vpn.example.com:51820\nPostUp=x"), "newline rejected");
    Assert(!WgValidation.IsEndpoint("10:51820"), "shortened single-int IPv4 rejected");
    Assert(!WgValidation.IsEndpoint("192.168.1:51820"), "shortened 3-octet IPv4 rejected");
    Assert(!WgValidation.IsEndpoint("010.0.0.1:51820"), "octal IPv4 rejected");
    Assert(!WgValidation.IsEndpoint("1.2.3.4.5:51820"), "all-numeric non-IPv4 rejected");
});

Run("EmbeddedTunnel.ParseStats valid and overflow protection", () =>
{
    var data = new byte[80 + 136];
    BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(72), 1); // 1 peer
    var peer = data.AsSpan(80, 136);
    BinaryPrimitives.WriteUInt32LittleEndian(peer[0..], 1u << 3); // HAS_ENDPOINT
    BinaryPrimitives.WriteUInt16LittleEndian(peer[76..], 2); // AF_INET
    BinaryPrimitives.WriteUInt16BigEndian(peer[78..], 51820);
    peer[80] = 203; peer[81] = 0; peer[82] = 113; peer[83] = 5;
    BinaryPrimitives.WriteUInt64LittleEndian(peer[104..], 1234); // tx
    BinaryPrimitives.WriteUInt64LittleEndian(peer[112..], 5678); // rx
    var ft = new DateTimeOffset(2026, 11, 20, 10, 0, 0, TimeSpan.Zero).ToFileTime();
    BinaryPrimitives.WriteUInt64LittleEndian(peer[120..], (ulong)ft);

    var stats = EmbeddedTunnel.ParseStats(data);
    Assert(stats is not null, "parsed stats");
    AssertEqual(1234L, stats!.TxBytes, "tx");
    AssertEqual(5678L, stats.RxBytes, "rx");
    AssertEqual("203.0.113.5:51820", stats.Endpoint, "endpoint");
    AssertEqual(ft, stats.LastHandshake!.Value.ToFileTime(), "handshake");

    // Overflow test: 2 peers where first claims huge AllowedIPsCount
    var bad = new byte[80 + 136 * 2];
    BinaryPrimitives.WriteUInt32LittleEndian(bad.AsSpan(72), 2);
    BinaryPrimitives.WriteUInt32LittleEndian(bad.AsSpan(80 + 128), 0x40000000u);
    Assert(EmbeddedTunnel.ParseStats(bad) is null, "overflow returns null");
});

Run("EmbeddedTunnel.ParseLog uses invariant time separator", () =>
{
    var buf = new byte[8 + 520];
    BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(0), 0xbadbabe);
    BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(4), 0);
    var ns = 1_700_000_000_123_456_700L;
    BinaryPrimitives.WriteInt64LittleEndian(buf.AsSpan(8), ns);
    Encoding.UTF8.GetBytes("[test] Handshake ok").CopyTo(buf, 16);

    var prev = CultureInfo.CurrentCulture;
    try
    {
        CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("fi-FI"); // uses '.' as time separator
        var lines = EmbeddedTunnel.ParseLog(buf);
        AssertEqual(1, lines.Count, "line count");
        Assert(lines[0].Length > 28 && lines[0][13] == ':' && lines[0][16] == ':', $"expected ':' separator, got {lines[0]}");
    }
    finally { CultureInfo.CurrentCulture = prev; }
});

Run("WireGuardUpdates parsers and version comparison", () =>
{
    const string sig = """
        untrusted comment: signature from wireguard
        RWQf6LRCGA9i53mlYecO4IzT51TGPpvWucNSCh1CBM0QTaLn73Y7GFO3
        0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef  wireguard-amd64-0.5.3.msi
        abcdef0123456789abcdef0123456789abcdef0123456789abcdef0123456789  wireguard-arm64-0.5.4.msi
        """;
    AssertEqual(new Version(0, 5, 3), WireGuardUpdates.ParseOfficialListing(sig, Architecture.X64));
    AssertEqual(new Version(0, 5, 4), WireGuardUpdates.ParseOfficialListing(sig, Architecture.Arm64));

    const string releaseJson = """
        {
          "tag_name": "v1.4.2",
          "draft": false,
          "prerelease": false,
          "assets": [
            {
              "name": "WGClient-Standalone-Setup-1.4.2.exe",
              "state": "uploaded",
              "browser_download_url": "https://github.com/adrianxx85/wireguard-gui-windows/releases/download/v1.4.2/WGClient-Standalone-Setup-1.4.2.exe"
            }
          ]
        }
        """;
    var rel = WireGuardUpdates.ParseStandaloneRelease(releaseJson);
    AssertEqual(new Version(1, 4, 2), rel.Version);
    Assert(WireGuardUpdates.IsNewer(new Version(1, 4, 2), new Version(1, 4, 1, 0)), "1.4.2 > 1.4.1.0");
    Assert(!WireGuardUpdates.IsNewer(new Version(1, 4, 2), new Version(1, 4, 2, 0)), "1.4.2 == 1.4.2.0");
});

Run("TunnelVm validation rejects invalid DNS and signed MTU", () =>
{
    var cfg = WgConfig.Parse(SampleConfig);
    var vm = new TunnelVm("test", cfg, TunnelOptions.FromConfig(cfg));
    vm.Dns = "192.168.1.1/24";
    Assert(!vm.TryGetOptions(out _, out var dnsErr) && dnsErr!.Contains("DNS"), "invalid dns rejected");

    vm.Dns = "1.1.1.1";
    vm.MtuText = "+1420";
    Assert(!vm.TryGetOptions(out _, out var mtuErr) && mtuErr!.Contains("MTU"), "signed mtu rejected");

    vm.MtuText = "1420";
    vm.Endpoint = "";
    Assert(vm.TryGetOptions(out var opts, out _), "valid options");
    Assert(!vm.EffectivePreview.Contains("Endpoint ="), "cleared endpoint removed from preview");
    AssertEqual(1420, opts.Mtu);
});

Run("ManagerService.CreateSnapshot never exposes PrivateKey or PresharedKey", () =>
{
    var cfg = WgConfig.Parse(SampleConfig);
    var opts = TunnelOptions.FromConfig(cfg);
    var snapshot = ManagerService.CreateSnapshot("office", cfg, opts, TunnelState.Running);
    var json = System.Text.Json.JsonSerializer.Serialize(snapshot, ManagerProtocol.Json);
    Assert(!json.Contains("AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA="), "private key leaked in snapshot");
    Assert(!json.Contains("CCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCC="), "preshared key leaked in snapshot");
    Assert(snapshot.EffectivePreview.Contains("(verborgen)"), "secrets masked in preview");

    var roVm = new TunnelVm(snapshot);
    Assert(roVm.IsReadOnly, "read-only vm");
    Assert(roVm.Original is null, "no raw config on standard-user vm");
    Assert(!roVm.CanRemove && !roVm.CanExport && !roVm.CanCopyServerPeer && !roVm.CanSave, "admin actions disabled");
    Assert(roVm.CanToggle, "toggle remains enabled for standard users");
});

Run("ManagerClient and ManagerService Named Pipe IPC round-trip", () =>
{
    var pipeName = "WGClientTest_" + Guid.NewGuid().ToString("N");
    using var cts = new CancellationTokenSource();
    var connected = false;
    var serverTask = ManagerService.RunPipeServerAsync(pipeName, security: null, (req, _) =>
    {
        switch (req.Command)
        {
            case "ping": return Task.FromResult(new ManagerResponse(true));
            case "list":
                var cfg = WgConfig.Parse(SampleConfig);
                return Task.FromResult(new ManagerResponse(true, Tunnels: [ManagerService.CreateSnapshot("home", cfg, TunnelOptions.FromConfig(cfg), TunnelState.Disconnected)]));
            case "connect" when req.Name == "home":
                connected = true;
                return Task.FromResult(new ManagerResponse(true, Running: true, State: TunnelState.Running));
            case "disconnect" when req.Name == "home":
                connected = false;
                return Task.FromResult(new ManagerResponse(true, State: TunnelState.Disconnected));
            case "log":
                return Task.FromResult(new ManagerResponse(true, Log: "2026-11-24 08:00:00.000000: [home] OK"));
            default:
                return Task.FromResult(new ManagerResponse(false, "Abgelehnt"));
        }
    }, cts.Token);

    try
    {
        Assert(ManagerClient.PingAsync(pipeName).GetAwaiter().GetResult(), "ping ok");
        var list = ManagerClient.ListAsync(pipeName).GetAwaiter().GetResult();
        AssertEqual(1, list.Count, "list count");
        AssertEqual("home", list[0].Name, "tunnel name");
        Assert(ManagerClient.ConnectAsync("home", pipeName).GetAwaiter().GetResult(), "connect ok");
        Assert(connected, "server marked connected");
        ManagerClient.DisconnectAsync("home", pipeName).GetAwaiter().GetResult();
        Assert(!connected, "server marked disconnected");
        var log = ManagerClient.DumpLogAsync("home", pipeName).GetAwaiter().GetResult();
        Assert(log.Contains("[home] OK"), "log returned");

        var unknownFailed = false;
        try { ManagerClient.ConnectAsync("unknown", pipeName).GetAwaiter().GetResult(); }
        catch (InvalidOperationException) { unknownFailed = true; }
        Assert(unknownFailed, "unknown tunnel rejected");
    }
    finally
    {
        cts.Cancel();
        serverTask.GetAwaiter().GetResult();
    }
});

Run("TunnelCommand.TryParse shortcut arguments", () =>
{
    Assert(TunnelCommand.TryParse(["/connect", "home"], out var a, out var n), "connect parsed");
    AssertEqual(TunnelAction.Connect, a, "connect action");
    AssertEqual("home", n, "connect name");
    Assert(TunnelCommand.TryParse(["/DISCONNECT", " office "], out a, out n), "disconnect case-insensitive");
    AssertEqual(TunnelAction.Disconnect, a, "disconnect action");
    AssertEqual("office", n, "trimmed name");
    Assert(TunnelCommand.TryParse(["/toggle", "home"], out a, out _), "toggle parsed");
    AssertEqual(TunnelAction.Toggle, a, "toggle action");

    Assert(!TunnelCommand.TryParse(["/connect"], out _, out _), "missing name");
    Assert(!TunnelCommand.TryParse(["/connect", " "], out _, out _), "blank name");
    Assert(!TunnelCommand.TryParse(["/connect", "a\"b"], out _, out _), "quote in name");
    Assert(!TunnelCommand.TryParse(["/manager", "home"], out _, out _), "other switch");
    Assert(!TunnelCommand.TryParse(["C:\\x\\home.conf"], out _, out _), "conf import untouched");

    AssertEqual("/toggle \"home\"", DesktopShortcut.Arguments("home", TunnelAction.Toggle), "shortcut arguments");
    AssertEqual("WG home verbinden.lnk", DesktopShortcut.FileName("home", TunnelAction.Connect), "shortcut file name");
});

Run("TunnelCommand.ExecuteAsync connect/disconnect/toggle decisions", () =>
{
    var fake = new FakeTunnelControl();
    string Exec(TunnelAction action, string name) => TunnelCommand.ExecuteAsync(action, name, fake).GetAwaiter().GetResult();

    fake.States["Home"] = TunnelState.Disconnected;
    Exec(TunnelAction.Connect, "home");
    AssertEqual("+Home", fake.Calls.Single(), "connect uses stored name casing");
    AssertEqual(TunnelState.Running, fake.States["Home"], "connected");

    fake.Calls.Clear();
    var msg = Exec(TunnelAction.Connect, "Home");
    Assert(fake.Calls.Count == 0 && msg.Contains("bereits"), "running tunnel is not restarted");

    Exec(TunnelAction.Toggle, "Home");
    AssertEqual("-Home", fake.Calls.Single(), "toggle disconnects running tunnel");
    fake.Calls.Clear();
    Exec(TunnelAction.Toggle, "Home");
    AssertEqual("+Home", fake.Calls.Single(), "toggle connects stopped tunnel");

    fake.Calls.Clear();
    fake.States["Home"] = TunnelState.Starting;
    msg = Exec(TunnelAction.Connect, "Home");
    Assert(fake.Calls.Count == 0 && msg.Contains("verbindet bereits"), "connect on starting tunnel does not restart it");

    fake.Calls.Clear();
    fake.States["Home"] = TunnelState.Starting;
    Exec(TunnelAction.Toggle, "Home");
    AssertEqual("-Home", fake.Calls.Single(), "toggle disconnects starting tunnel");

    fake.Calls.Clear();
    msg = Exec(TunnelAction.Disconnect, "Home");
    Assert(fake.Calls.Count == 0 && msg.Contains("nicht verbunden"), "disconnect on stopped tunnel is a no-op");

    var unknownFailed = false;
    try { Exec(TunnelAction.Connect, "missing"); }
    catch (InvalidOperationException) { unknownFailed = true; }
    Assert(unknownFailed, "unknown tunnel rejected");
});

Run("DesktopShortcut.Create writes a shell link", () =>
{
    var dir = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "WGClientTest_" + Guid.NewGuid().ToString("N"));
    System.IO.Directory.CreateDirectory(dir);
    try
    {
        var path = DesktopShortcut.Create("home", TunnelAction.Toggle, dir);
        AssertEqual(System.IO.Path.Combine(dir, "WG home umschalten.lnk"), path, "path");
        var bytes = System.IO.File.ReadAllBytes(path);
        Assert(bytes.Length > 76 && bytes[0] == 0x4C && bytes[1] == 0, "shell link header");
        var unicode = Encoding.Unicode.GetString(bytes) + Encoding.Unicode.GetString(bytes, 1, bytes.Length - 1);
        Assert(unicode.Contains("/toggle \"home\""), "arguments stored");
        DesktopShortcut.Create("home", TunnelAction.Toggle, dir); // vorhandene Verknüpfung wird ersetzt
    }
    finally { System.IO.Directory.Delete(dir, recursive: true); }
});

Run("DesktopShortcut.Create rejects path traversal and invalid characters", () =>
{
    var dir = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "WGClientTest_" + Guid.NewGuid().ToString("N"));
    System.IO.Directory.CreateDirectory(dir);
    try
    {
        foreach (var bad in new[] { "..\\evil", "a/b", "a:b", "a\"b" })
        {
            var rejected = false;
            try { DesktopShortcut.Create(bad, TunnelAction.Connect, dir); }
            catch (ArgumentException) { rejected = true; }
            Assert(rejected, $"should reject {bad}");
        }
    }
    finally { System.IO.Directory.Delete(dir, recursive: true); }
});

Run("ManagerProtocol.ReadMessageAsync buffered chunks and max-size enforcement", () =>
{
    var bigLog = new string('x', 20_000);
    var ms = new MemoryStream();
    ManagerProtocol.WriteMessageAsync(ms, new ManagerResponse(true, Log: bigLog), CancellationToken.None).GetAwaiter().GetResult();
    ms.Position = 0;
    var parsed = ManagerProtocol.ReadMessageAsync<ManagerResponse>(ms, ManagerProtocol.MaxResponseBytes, CancellationToken.None).GetAwaiter().GetResult();
    Assert(parsed is { Ok: true } && parsed.Log == bigLog, "large buffered response round-trip");

    ms.Position = 0;
    var tooBig = false;
    try { ManagerProtocol.ReadMessageAsync<ManagerResponse>(ms, 1024, CancellationToken.None).GetAwaiter().GetResult(); }
    catch (InvalidDataException) { tooBig = true; }
    Assert(tooBig, "oversized message rejected");
});

Run("ManagerClient verifies pipe owner SID and RunPipeServerAsync enforces FirstPipeInstance", () =>
{
    var pipeName = "WGClientSecTest_" + Guid.NewGuid().ToString("N");
    using var cts = new CancellationTokenSource();
    var serverTask = ManagerService.RunPipeServerAsync(pipeName, security: null,
        (_, _) => Task.FromResult(new ManagerResponse(true)), cts.Token);
    try
    {
        // Eigener Benutzer als erwarteter Besitzer passt; LocalSystem muss bei diesem Test-Server fehlschlagen.
        using var identity = WindowsIdentity.GetCurrent();
        Assert(ManagerClient.PingAsync(pipeName, expectedOwner: identity.User).GetAwaiter().GetResult(), "current user owner accepted");
        var wrongOwnerRejected = false;
        try { ManagerClient.ListAsync(pipeName, expectedOwner: ManagerClient.SystemSid).GetAwaiter().GetResult(); }
        catch (UnauthorizedAccessException) { wrongOwnerRejected = true; }
        Assert(wrongOwnerRejected, "mismatched pipe owner rejected");

        // Zweiter Server mit FirstPipeInstance auf demselben Namen muss scheitern (Schutz gegen Pipe-Squatting).
        var squatFailed = false;
        try
        {
            using var cts2 = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            ManagerService.RunPipeServerAsync(pipeName, security: null,
                (_, _) => Task.FromResult(new ManagerResponse(true)), cts2.Token).GetAwaiter().GetResult();
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException) { squatFailed = true; }
        Assert(squatFailed, "second FirstPipeInstance server rejected");
    }
    finally
    {
        cts.Cancel();
        serverTask.GetAwaiter().GetResult();
    }
});

Run("WgConfig Validate checks keys, duplicate Interface and CRLF injection", () =>
{
    var valid = WgConfig.Parse(SampleConfig);
    AssertEqual(0, valid.Validate().Count, "sample config valid");

    var badKey = WgConfig.Parse(SampleConfig.Replace("AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA=", "not-a-key"));
    Assert(badKey.Validate().Any(e => e.Contains("PrivateKey")), "invalid private key rejected");

    var dupIface = WgConfig.Parse(SampleConfig + "\n[Interface]\nPrivateKey = AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA=\n");
    Assert(dupIface.Validate().Any(e => e.Contains("[Interface]")), "duplicate interface rejected");

    var crlfRejected = false;
    try { valid.Interface!.Set("DNS", "1.1.1.1\nPostUp = calc.exe"); }
    catch (ArgumentException) { crlfRejected = true; }
    Assert(crlfRejected, "CRLF value rejected in WgSection.Set");
});

Run("EmbeddedTunnel.ParseLog keeps full 512-byte line without null terminator", () =>
{
    var buf = new byte[8 + 520];
    BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(0), 0xbadbabe);
    BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(4), 0);
    BinaryPrimitives.WriteInt64LittleEndian(buf.AsSpan(8), 1_700_000_000_000_000_000L);
    Array.Fill(buf, (byte)'A', 16, 512);
    var lines = EmbeddedTunnel.ParseLog(buf);
    AssertEqual(1, lines.Count, "512-byte line preserved");
    Assert(lines[0].EndsWith(new string('A', 512)), "full 512 chars decoded");
});

Run("TunnelOptions.FromConfig detects non-canonical default IPv6 route", () =>
{
    var cfg = WgConfig.Parse(SampleConfig.Replace("0.0.0.0/0, ::/0", "0.0.0.0/0, 0::/0"));
    var opts = TunnelOptions.FromConfig(cfg);
    Assert(opts.Mode == RouteMode.FullTunnel && opts.IncludeIPv6 && opts.KillSwitch, "0::/0 recognized as default v6");
});

Run("WireGuardUpdates.ParseStandaloneRelease throws InvalidDataException on incomplete JSON", () =>
{
    var threwInvalidData = false;
    try { WireGuardUpdates.ParseStandaloneRelease("{}"); }
    catch (InvalidDataException) { threwInvalidData = true; }
    Assert(threwInvalidData, "missing properties throw InvalidDataException");
});

Run("NewTunnelVm wizard validation, strict PeerHost and IPv6-only reset", () =>
{
    var vm = new NewTunnelVm(_ => false, [], ["192.168.178.0/24"]);
    vm.Scenario = TunnelScenario.PointToPoint;
    Assert(!vm.NextAsync().GetAwaiter().GetResult() && vm.Step == 1, "step 0 -> 1");

    vm.Name = "p2p-test";
    vm.Address = "10.99.0.2/32";
    Assert(!vm.NextAsync().GetAwaiter().GetResult() && vm.Step == 2, "step 1 -> 2");
    AssertEqual("10.99.0.1/32", vm.PeerAddress, "auto peer address set");

    // Ungültige verkürzte/oktale IPv4-Adressen müssen in Point-to-Point abgelehnt werden.
    vm.ServerPublicKey = WgKeys.PublicKey(WgKeys.GeneratePrivateKey());
    vm.Endpoint = "peer.example.com:51820";
    vm.PeerAddress = "010.99.0.1/32";
    Assert(!vm.NextAsync().GetAwaiter().GetResult() && vm.Step == 2 && vm.Error is not null, "octal peer address rejected");
    vm.PeerAddress = "10.99.1/32";
    Assert(!vm.NextAsync().GetAwaiter().GetResult() && vm.Step == 2 && vm.Error is not null, "shortened peer address rejected");

    // Wechsel zurück auf IPv6-only muss den alten automatischen IPv4-Peer leeren.
    vm.PeerAddress = "10.99.0.1/32";
    vm.Back();
    vm.Address = "fd00:1::2/128";
    Assert(!vm.NextAsync().GetAwaiter().GetResult() && vm.Step == 2, "back to step 2 with v6");
    AssertEqual("", vm.PeerAddress, "stale auto v4 peer address cleared");

    vm.PeerAddress = "fd00:1::1/128";
    Assert(!vm.NextAsync().GetAwaiter().GetResult() && vm.Step == 3, "step 2 -> 3");
    Assert(vm.NextAsync().GetAwaiter().GetResult() && vm.Result is not null, "wizard completed");
    var built = WgConfig.Parse(vm.Result!.Value.Config);
    AssertEqual(0, built.Validate().Count, "generated config valid");
});

Run("ServerPeer.Snippet uses strict IP parsing and masks PSK", () =>
{
    var pub = "BBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBB=";
    var psk = "CCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCC=";
    var masked = ServerPeer.Snippet("laptop", pub, psk, "10.8.0.2/32, 010.0.0.1/32", maskPresharedKey: true);
    Assert(masked.Contains("AllowedIPs = 10.8.0.2/32"), "valid v4 included");
    Assert(!masked.Contains("8.0.0.1"), "octal v4 ignored");
    Assert(!masked.Contains(psk) && masked.Contains("(verborgen)"), "psk masked");
});

Run("TunnelVm normalizes Keepalive 0 to null", () =>
{
    var cfg = WgConfig.Parse(SampleConfig);
    var vm = new TunnelVm("test", cfg, TunnelOptions.FromConfig(cfg));
    vm.KeepaliveText = "0";
    Assert(vm.TryGetOptions(out var opts, out _), "keepalive 0 valid");
    Assert(opts.PersistentKeepalive is null, "keepalive 0 normalized to null");
});

Run("WgConfig.Parse preserves '#' in script directives and strips UTF-8 BOM", () =>
{
    const string scriptConfig = "\uFEFF[Interface]\n" +
        "PrivateKey = AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA=\n" +
        "Address = 10.8.0.2/32 # inline comment\n" +
        "PostUp = powershell -Command \"# keep hash; Write-Host ok\"\n" +
        "PreDown = cmd /c echo #not-a-comment\n\n" +
        "[Peer]\n" +
        "PublicKey = BBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBB=\n" +
        "AllowedIPs = 0.0.0.0/0 # comment\n";
    var cfg = WgConfig.Parse(scriptConfig);
    AssertEqual(0, cfg.Validate().Count, "config with BOM and script directives valid");
    AssertEqual("10.8.0.2/32", cfg.Interface!.Get("Address"), "inline comment stripped for Address");
    AssertEqual("powershell -Command \"# keep hash; Write-Host ok\"", cfg.Interface.Get("PostUp"), "hash preserved in PostUp");
    AssertEqual("cmd /c echo #not-a-comment", cfg.Interface.Get("PreDown"), "hash preserved in PreDown");
    AssertEqual("0.0.0.0/0", cfg.Peers.Single().Get("AllowedIPs"), "inline comment stripped for AllowedIPs");
});

Run("TunnelStore validates names, migrates legacy profiles and tracks fingerprint", () =>
{
    var root = Path.Combine(Path.GetTempPath(), "WGClientStoreTest_" + Guid.NewGuid().ToString("N"));
    try
    {
        var store = new TunnelStore(root, verifySecurity: false);
        store.EnsureCreated();

        foreach (var bad in new[] { "..\\evil", "a/b", "a:b", ".hidden", "trail.", "" })
        {
            var rejected = false;
            try { store.ReadProfile(bad); }
            catch (ArgumentException) { rejected = true; }
            Assert(rejected, $"ReadProfile should reject {bad}");

            rejected = false;
            try { TunnelStore.ActivePath(bad); }
            catch (ArgumentException) { rejected = true; }
            Assert(rejected, $"ActivePath should reject {bad}");
        }

        // Legacy .conf + .json lesen und beim Speichern migrieren
        var legacyConf = Path.Combine(root, "tunnels", "office.conf");
        var legacyJson = Path.Combine(root, "tunnels", "office.json");
        File.WriteAllText(legacyConf, SampleConfig);
        File.WriteAllText(legacyJson, """{"Dns":"9.9.9.9","Mode":"FullTunnel"}""");

        AssertEqual("office", store.ListNames().Single(), "legacy tunnel listed");
        var fp1 = store.GetProfilesFingerprint();
        var loaded = store.ReadProfile("office");
        AssertEqual("9.9.9.9", loaded.Options!.Dns, "legacy options read");

        var updatedOpts = TunnelOptions.FromConfig(WgConfig.Parse(SampleConfig));
        updatedOpts.Dns = "1.1.1.1";
        store.SaveProfile("office", SampleConfig, updatedOpts);
        Assert(!File.Exists(legacyConf) && !File.Exists(legacyJson), "legacy files removed after migration");
        var fp2 = store.GetProfilesFingerprint();
        Assert(fp1 != fp2, "fingerprint changes on profile save");

        var roundTrip = store.ReadProfile("office");
        AssertEqual("1.1.1.1", roundTrip.Options!.Dns, "migrated profile round-trip");

        store.WriteActive("office", SampleConfig);
        Assert(File.Exists(Path.Combine(root, "active", "office.conf")), "active config written");
        store.Delete("office");
        AssertEqual(0, store.ListNames().Count(), "deleted tunnel removed from listing");
        Assert(!File.Exists(Path.Combine(root, "active", "office.conf")), "active config deleted");
    }
    finally
    {
        if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
    }
});

Run("ServiceFiles.Verify rejects user-writable directory", () =>
{
    var dir = Path.Combine(Path.GetTempPath(), "WGClientSecFilesTest_" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(dir);
    try
    {
        var exe = Path.Combine(dir, "WGClient.exe");
        File.WriteAllText(exe, "dummy");
        var rejected = false;
        try { ServiceFiles.Verify(exe); }
        catch (IOException) { rejected = true; }
        Assert(rejected, "user-writable temp folder must be rejected by ServiceFiles.Verify");
    }
    finally { Directory.Delete(dir, recursive: true); }
});

Run("ManagerService passes cancellation token to handler and ManagerClient propagates caller cancel", () =>
{
    var pipeName = "WGClientCancelTest_" + Guid.NewGuid().ToString("N");
    using var serverCts = new CancellationTokenSource();
    var handlerStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var handlerCancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

    var serverTask = ManagerService.RunPipeServerAsync(pipeName, security: null, async (_, token) =>
    {
        handlerStarted.TrySetResult();
        try { await Task.Delay(Timeout.Infinite, token); }
        catch (OperationCanceledException)
        {
            handlerCancelled.TrySetResult();
            throw;
        }
        return new ManagerResponse(true);
    }, serverCts.Token);

    try
    {
        // Expliziter Abbruch durch den Client darf nicht in InvalidOperationException verpackt werden.
        using var preCancelled = new CancellationTokenSource();
        preCancelled.Cancel();
        var gotCanceled = false;
        try { ManagerClient.ListAsync("WGClientMissing_" + Guid.NewGuid().ToString("N"), preCancelled.Token).GetAwaiter().GetResult(); }
        catch (OperationCanceledException) { gotCanceled = true; }
        Assert(gotCanceled, "caller cancellation propagates OperationCanceledException");

        // Server-Shutdown bricht laufenden Handler sauber ab, ohne zu hängen.
        var inflight = ManagerClient.ListAsync(pipeName);
        Assert(handlerStarted.Task.Wait(TimeSpan.FromSeconds(3)), "handler entered");
        serverCts.Cancel();
        Assert(handlerCancelled.Task.Wait(TimeSpan.FromSeconds(3)), "handler received server cancellation");
        Assert(serverTask.Wait(TimeSpan.FromSeconds(3)), "server exited promptly");
        try { inflight.GetAwaiter().GetResult(); } catch { /* erwarteter Abbruch durch Server-Shutdown */ }
    }
    finally
    {
        serverCts.Cancel();
        serverTask.Wait(TimeSpan.FromSeconds(3));
    }
});

Run("MainVm enforces administrator privileges for mutating actions", () =>
{
    var vm = new MainVm(isAdmin: false);
    var cfg = WgConfig.Parse(SampleConfig);
    var snapshot = ManagerService.CreateSnapshot("home", cfg, TunnelOptions.FromConfig(cfg), TunnelState.Disconnected);
    var tunnel = new TunnelVm(snapshot);
    vm.Tunnels.Add(tunnel);

    bool ThrowsUnauth(Action act)
    {
        try { act(); return false; }
        catch (UnauthorizedAccessException) { return true; }
    }

    Assert(ThrowsUnauth(() => vm.Add("x", SampleConfig, _ => true)), "Add requires admin");
    Assert(ThrowsUnauth(() => vm.Import("x.conf", _ => true)), "Import requires admin");
    Assert(ThrowsUnauth(() => vm.Export(tunnel, "out.conf")), "Export requires admin");
    Assert(ThrowsUnauth(() => vm.SaveAsync(tunnel).GetAwaiter().GetResult()), "SaveAsync requires admin");
    Assert(ThrowsUnauth(() => vm.DeleteAsync(tunnel).GetAwaiter().GetResult()), "DeleteAsync requires admin");
});

Console.WriteLine($"Tests: {passed} passed, {failed} failed.");
return failed == 0 ? 0 : 1;

sealed class FakeTunnelControl : ITunnelControl
{
    public Dictionary<string, TunnelState> States { get; } = new(StringComparer.Ordinal);
    public List<string> Calls { get; } = [];

    public Task<IReadOnlyList<(string Name, TunnelState State)>> GetStatesAsync() =>
        Task.FromResult<IReadOnlyList<(string Name, TunnelState State)>>(States.Select(kv => (kv.Key, kv.Value)).ToList());

    public Task<bool> ConnectAsync(string name)
    {
        Calls.Add("+" + name);
        States[name] = TunnelState.Running;
        return Task.FromResult(true);
    }

    public Task DisconnectAsync(string name)
    {
        Calls.Add("-" + name);
        States[name] = TunnelState.Disconnected;
        return Task.CompletedTask;
    }
}
