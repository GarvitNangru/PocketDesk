using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace PocketDesk;

/// <summary>The certificate for the https address. Made on this PC, for this PC only, and it cannot sign other certificates.</summary>
static class Certs
{
    public static X509Certificate2 Server { get; private set; } = null!;
    /// <summary>LAN IPv4 addresses, the one with a default gateway first.</summary>
    public static string[] Ips { get; private set; } = Array.Empty<string>();

    static readonly string[] Names = { "localhost", Environment.MachineName.ToLowerInvariant(), Environment.MachineName.ToLowerInvariant() + ".local" };

    public static void Ensure()
    {
        Ips = LanIPv4();
        string path = Path.Combine(Program.DataDir, "server.key");
        if (File.Exists(path))
        {
            try
            {
                var c = Load(ProtectedData.Unprotect(File.ReadAllBytes(path), null, DataProtectionScope.CurrentUser));
                if (c.NotAfter > DateTime.Now.AddDays(30) && Names.Append("127.0.0.1").Concat(Ips).All(n => c.MatchesHostname(n))) { Server = c; return; }
                c.Dispose();
            }
            catch (CryptographicException ex) { AppLog.Write("certificate unreadable, making a new one: " + ex.Message); }
        }
        using var fresh = Create();
        var bytes = fresh.Export(X509ContentType.Pfx);
        File.WriteAllBytes(path, ProtectedData.Protect(bytes, null, DataProtectionScope.CurrentUser));
        Server = Load(bytes);
        AppLog.Write("made a new certificate for " + string.Join(", ", Ips.Concat(Names)));
    }

    /// <summary>False for a name that is not ours: a website can point its own name at this PC to get past the browser's same-site rules.</summary>
    public static bool IsOwnHost(string host) => IPAddress.TryParse(host.Trim('[', ']'), out _) || Names.Contains(host.ToLowerInvariant());

    static X509Certificate2 Load(byte[] pfx) => X509CertificateLoader.LoadPkcs12(pfx, null, X509KeyStorageFlags.UserKeySet);

    static X509Certificate2 Create()
    {
        using var key = RSA.Create(2048);
        var req = new CertificateRequest("CN=PocketDesk on " + Environment.MachineName, key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        req.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
        req.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyEncipherment, true));
        req.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(new OidCollection { new Oid("1.3.6.1.5.5.7.3.1") }, false));
        var san = new SubjectAlternativeNameBuilder();
        foreach (var ip in Ips) san.AddIpAddress(IPAddress.Parse(ip));
        san.AddIpAddress(IPAddress.Loopback);
        foreach (var n in Names) san.AddDnsName(n);
        req.CertificateExtensions.Add(san.Build());
        // Apple refuses certificates valid for more than 825 days.
        return req.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(800));
    }

    static string[] LanIPv4()
    {
        var found = new List<(string ip, bool gateway)>();
        foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (nic.OperationalStatus != OperationalStatus.Up || nic.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
            var props = nic.GetIPProperties();
            bool gw = props.GatewayAddresses.Any(g => g.Address.AddressFamily == AddressFamily.InterNetwork && !g.Address.Equals(IPAddress.Any));
            foreach (var a in props.UnicastAddresses)
            {
                if (a.Address.AddressFamily != AddressFamily.InterNetwork) continue;
                var s = a.Address.ToString();
                if (s.StartsWith("169.254.") || s.StartsWith("127.")) continue;
                found.Add((s, gw));
            }
        }
        return found.OrderByDescending(f => f.gateway).Select(f => f.ip).Distinct().ToArray();
    }
}
